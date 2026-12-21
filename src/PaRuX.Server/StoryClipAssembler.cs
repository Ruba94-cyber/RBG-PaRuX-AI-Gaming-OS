using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

// The service consumes only Core-owned provenance produced by StoryClipProvenance. No request fields are executable
// names, arguments, or paths. The returned file stays in private scratch storage until the caller disposes its lease.
internal sealed class StoryClipAssembler
{
    private const long MaximumClipOutputBytes = 16L * 1024 * 1024;
    private const long MaximumStoryOutputBytes = 128L * 1024 * 1024;
    private const long MaxClipDurationUs = 20_000_000;
    private static readonly SemaphoreSlim SingleAssembly = new(1, 1);
    // Access only while holding the admission; refuse another output if a previous workspace cannot be cleaned.
    private static string? _residualWorkspace;
    private readonly Func<CancellationToken, Task<StoryFfmpegLease?>> _resolve;
    internal enum ProgressMetric { OutTime, ClipFramesAt24Fps, StoryFramesAt24Fps }
    private readonly Func<string, string, IReadOnlyList<string>, ProgressMetric, CancellationToken, Task<long>> _run;

    internal StoryClipAssembler() : this(StoryManagedFfmpeg.ResolveAsync, RunAsync) { }

    internal StoryClipAssembler(Func<CancellationToken, Task<StoryFfmpegLease?>> resolve,
        Func<string, string, IReadOnlyList<string>, CancellationToken, Task<long>> run)
        : this(resolve, (binary, work, args, _, ct) => run(binary, work, args, ct)) { }

    internal StoryClipAssembler(Func<CancellationToken, Task<StoryFfmpegLease?>> resolve,
        Func<string, string, IReadOnlyList<string>, ProgressMetric, CancellationToken, Task<long>> run)
    {
        _resolve = resolve;
        _run = run;
    }

    internal Task<StoryAssemblyOutput> AssembleAsync(IReadOnlyList<StoryCoreOutput> sources, CancellationToken ct,
        StoryNarrationTrack? narration = null, bool portrait = false, bool fadeJoins = false) =>
        AssembleAsync(sources, LocalAiPaths.ComfyOutputRoot, Path.Combine(PaRuXDataRoot.Path, "story-assembly-work"), ct, narration, portrait, fadeJoins);

    internal async Task<StoryAssemblyOutput> AssembleAsync(IReadOnlyList<StoryCoreOutput> sources, string mediaRoot,
        string scratchRoot, CancellationToken ct, StoryNarrationTrack? narration = null, bool portrait = false, bool fadeJoins = false)
    {
        if (!await SingleAssembly.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Another local story assembly is running.");
        bool transferred = false;
        bool heldByUnconfirmedChild = false;
        void HoldUntilChildStops(StoryEncoderStillRunningException child, string workspace)
        {
            heldByUnconfirmedChild = true;
            _ = FinishUnconfirmedChildAsync(child, workspace);
        }
        try
        {
            if (_residualWorkspace is { } residual && !StoryAssemblyOutput.RemoveWorkspace(residual))
                throw new IOException("The previous story workspace could not be cleaned.");
            _residualWorkspace = null;
            var gaming = GamingChildGate.Ambient;
            StoryAssemblyOutput output = gaming == null
                ? await AssembleCoreAsync(sources, mediaRoot, scratchRoot, HoldUntilChildStops, ct, narration, portrait, fadeJoins).ConfigureAwait(false)
                : await gaming.RunAsync(ct, (linked, _) => AssembleCoreAsync(sources, mediaRoot, scratchRoot, HoldUntilChildStops, linked, narration, portrait, fadeJoins))
                    .ConfigureAwait(false);
            transferred = true;
            return output;
        }
        finally
        {
            if (!transferred && !heldByUnconfirmedChild) SingleAssembly.Release();
        }
    }

    private async Task<StoryAssemblyOutput> AssembleCoreAsync(IReadOnlyList<StoryCoreOutput> sources, string mediaRoot,
        string scratchRoot, Action<StoryEncoderStillRunningException, string> hold, CancellationToken ct,
        StoryNarrationTrack? narration, bool portrait, bool fadeJoins)
    {
        if (sources.Count is < 1 or > StoryClipProvenance.MaximumClips)
            throw new InvalidDataException("A story must contain between one and twelve verified clips.");
        if (portrait && narration?.HoldLastFrame == true) throw new InvalidDataException("This narration mode is landscape-only.");
        if (fadeJoins && (portrait || narration is not null || sources.Count < 2))
            throw new InvalidDataException("Fade joins require at least two silent landscape storyboard clips.");
        if (narration != null && narration.SceneCount != sources.Count)
            throw new InvalidDataException("Story narration does not match the ordered scene count.");
        long total = 0;
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (source.SizeBytes < 12 || source.SizeBytes > StoryClipProvenance.MaximumBytes - total || !paths.Add(source.Path))
                throw new InvalidDataException("The selected video inputs exceed the assembly limits or are duplicated.");
            total += source.SizeBytes;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(4));
        using StoryFfmpegLease executable = await _resolve(limit.Token).ConfigureAwait(false)
            ?? throw new StoryRuntimeUnavailableException();
        string work = CreatePrivateWorkDirectory(scratchRoot);
        bool retain = false;
        try
        {
            var readyFiles = new List<string>(sources.Count);
            int storyFrameCount = 0;
            long normalizedBytes = 0;
            const string narrationBasename = "narration.pcm";
            string narrationPath = Path.Combine(work, narrationBasename);
            await using (FileStream? track = narration == null ? null : new FileStream(narrationPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            for (int i = 0; i < sources.Count; i++)
            {
                limit.Token.ThrowIfCancellationRequested();
                StoryCoreOutput source = sources[i];
                string ordinal = (i + 1).ToString("00", CultureInfo.InvariantCulture);
                string input = "source-" + ordinal + (source.MediaType == "video/mp4" ? ".mp4" : ".webm");
                string normalized = "clip-" + ordinal + ".mp4";
                string stage = Path.Combine(work, input);
                await using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (!await StoryClipProvenance.VerifyAsync(source, mediaRoot, limit.Token, file).ConfigureAwait(false))
                        throw new InvalidDataException("A selected Core clip changed or is no longer available.");
                    await file.FlushAsync(limit.Token).ConfigureAwait(false);
                }

                long normalizedDuration = await _run(executable.Path, work, NormalizeArgs(input, normalized, source.MediaType, portrait),
                    ProgressMetric.ClipFramesAt24Fps, limit.Token).ConfigureAwait(false);
                long length = await RequireNormalizedMp4Async(Path.Combine(work, normalized), MaximumClipOutputBytes, limit.Token)
                    .ConfigureAwait(false);
                if (normalizedDuration is < 100_000 or > MaxClipDurationUs || length > MaximumStoryOutputBytes - normalizedBytes)
                    throw new InvalidDataException("A story clip exceeded the supported duration or output size.");
                int clipFrames = (int)((normalizedDuration * 24 + 500_000) / 1_000_000);
                if (fadeJoins)
                {
                    bool fadeIn = i > 0, fadeOut = i + 1 < sources.Count;
                    string filter = BuildFadeJoinFilter(clipFrames, fadeIn, fadeOut);
                    string faded = "fade-" + ordinal + ".mp4";
                    long fadedDuration = await _run(executable.Path, work, DerivedClipArgs(normalized, faded, filter),
                        ProgressMetric.ClipFramesAt24Fps, limit.Token).ConfigureAwait(false);
                    if (fadedDuration != FrameDurationUs(clipFrames))
                        throw new InvalidDataException("The generated fade changed the planned scene length.");
                    length = await RequireNormalizedMp4Async(Path.Combine(work, faded), MaximumClipOutputBytes, limit.Token, clipFrames)
                        .ConfigureAwait(false);
                    if (length > MaximumStoryOutputBytes - normalizedBytes)
                        throw new InvalidDataException("The faded story exceeded the output size limit.");
                    File.Delete(Path.Combine(work, normalized));
                    normalized = faded;
                }
                int required = narration?.HoldLastFrame == true ? narration.RequiredFramesAt24Fps(i) : 0;
                if (required > clipFrames)
                {
                    if (FrameDurationUs(required) > MaxClipDurationUs) throw new StoryNarrationTooLongException();
                    string padded = "held-" + ordinal + ".mp4";
                    long heldDuration = await _run(executable.Path, work, HoldLastFrameArgs(normalized, padded, required - clipFrames),
                        ProgressMetric.ClipFramesAt24Fps, limit.Token).ConfigureAwait(false);
                    if (heldDuration != FrameDurationUs(required))
                        throw new InvalidDataException("The generated last-frame extension has an unexpected length.");
                    length = await RequireNormalizedMp4Async(Path.Combine(work, padded), MaximumClipOutputBytes, limit.Token, required)
                        .ConfigureAwait(false);
                    if (length > MaximumStoryOutputBytes - normalizedBytes)
                        throw new InvalidDataException("The extended story exceeded the output size limit.");
                    File.Delete(Path.Combine(work, normalized));
                    normalized = padded;
                    clipFrames = required;
                }
                int nextFrameCount = storyFrameCount + clipFrames;
                if (narration != null && track != null)
                {
                    long sceneStart = FrameDurationUs(storyFrameCount);
                    await narration.AppendSceneAsync(i, sceneStart, FrameDurationUs(nextFrameCount) - sceneStart, work, track,
                        async (audio, pcm, frames, token) =>
                        {
                            _ = await _run(executable.Path, work, ResampleNarrationArgs(audio, pcm, frames), ProgressMetric.OutTime, token)
                                .ConfigureAwait(false);
                        }, limit.Token, narration.HoldLastFrame ? clipFrames : null).ConfigureAwait(false);
                }
                storyFrameCount = nextFrameCount;
                normalizedBytes += length;
                File.Delete(stage);
                readyFiles.Add(normalized);
            }

            // Only our fixed ASCII basenames can appear here; use FFmpeg's own safe concat enforcement too.
            string list = "ffconcat version 1.0\n" + string.Join('\n', readyFiles.Select(file => "file " + file)) + "\n";
            await File.WriteAllTextAsync(Path.Combine(work, "clips.ffconcat"), list, Encoding.ASCII, limit.Token).ConfigureAwait(false);
            const string finalName = "story.mp4";
            long finalDuration = await _run(executable.Path, work, narration == null ? ConcatArgs(finalName)
                : NarratedConcatArgs(narrationBasename, finalName), ProgressMetric.StoryFramesAt24Fps, limit.Token).ConfigureAwait(false);
            // Any truncation, missing input, or unexpectedly different timeline fails closed.
            if (finalDuration != FrameDurationUs(storyFrameCount))
                throw new InvalidDataException("The resulting story duration does not match the ordered scenes.");
            limit.Token.ThrowIfCancellationRequested();
            foreach (string name in readyFiles) File.Delete(Path.Combine(work, name));
            File.Delete(Path.Combine(work, "clips.ffconcat"));
            if (narration != null) File.Delete(narrationPath);
            StoryAssemblyOutput output = await StoryAssemblyOutput.BindAsync(work, MaximumStoryOutputBytes,
                finalDuration, ReleaseDeliveryAdmission, limit.Token, portrait, narrated: narration is not null,
                holdNarration: narration?.HoldLastFrame == true, exactSilentFrames: fadeJoins ? storyFrameCount : null).ConfigureAwait(false);
            retain = true;
            return output;
        }
        catch (StoryEncoderStillRunningException ex)
        {
            // The owned encoder may still write. Retain the protected workspace and keep admission
            // closed until the exact process is confirmed exited; never delete in this finally.
            retain = true;
            hold(ex, work);
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new TimeoutException("Local story assembly exceeded its time limit.");
        }
        finally
        {
            if (!retain && !StoryAssemblyOutput.RemoveWorkspace(work)) _residualWorkspace = work;
        }
    }

    private static async Task FinishUnconfirmedChildAsync(StoryEncoderStillRunningException child, string work)
    {
        try
        {
            await child.Process.WaitForExitAsync().ConfigureAwait(false);
            if (!child.Process.HasExited) return;
            child.Owned.Dispose();
            child.Process.Dispose();
            if (!StoryAssemblyOutput.RemoveWorkspace(work)) _residualWorkspace = work;
            SingleAssembly.Release();
        }
        catch
        {
            // Still unconfirmed: leave the protected workspace and admission closed until Core restarts.
        }
    }

    private static void ReleaseDeliveryAdmission(string? residual)
    {
        _residualWorkspace = residual;
        SingleAssembly.Release();
    }

    internal static string CreatePrivateWorkDirectory(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
            || root.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("Story assembly requires a local scratch directory.");
        root = Path.GetFullPath(root);
        if (OperatingSystem.IsWindows()
            && new DriveInfo(Path.GetPathRoot(root)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("Story assembly requires a local scratch drive.");
        RefuseRedirects(root, allowMissing: true);
        Directory.CreateDirectory(root);
        RefuseRedirects(root, allowMissing: false);
        string path = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (Directory.Exists(path)) throw new IOException("Story assembly workspace already exists.");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            if (!LocalFileProtection.RestrictToCurrentUser(path))
            {
                StoryAssemblyOutput.RemoveWorkspace(path);
                throw new IOException("The story workspace could not be restricted to the current user.");
            }
        }
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static void RefuseRedirects(string path, bool allowMissing)
    {
        for (string? directory = path; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            try
            {
                if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("Story assembly scratch storage is not an ordinary directory.");
            }
            catch (Exception ex) when (allowMissing && (ex is FileNotFoundException or DirectoryNotFoundException)) { }
        }
    }

    private static async Task<long> RequireNormalizedMp4Async(string path, long cap, CancellationToken ct, int? expectedFrames = null)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The generated story output is not an ordinary file.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
        return await RequireBoundedMp4Async(input, cap, ct, expectedFrames).ConfigureAwait(false);
    }

    internal static async Task<long> RequireBoundedMp4Async(FileStream input, long cap, CancellationToken ct, int? expectedFrames = null)
    {
        ct.ThrowIfCancellationRequested();
        long size = input.Length;
        if (size < 12 || size >= cap * 95 / 100)
            throw new InvalidDataException("The generated story output is missing or exceeded its file limit.");
        await VideoConcatFile.RequireCompleteMp4EnvelopeAsync(input, ct, expectedFrames).ConfigureAwait(false);
        if (input.Length != size) throw new InvalidDataException("The generated story output changed size.");
        return size;
    }

    private static readonly string[] CommonArgs = [
        "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-n", "-xerror",
        "-max_alloc", "67108864", "-progress", "pipe:1", "-protocol_whitelist", "file"
    ];

    // Normalize the display geometry, sample range and YUV matrix before stream-copy concatenation.
    private static IReadOnlyList<string> NormalizeArgs(string input, string output, string format, bool portrait) =>
        [.. CommonArgs, "-max_pixels", "2073600", "-threads", "2", "-probesize", "8388608", "-analyzeduration", "10000000",
            "-f", format == "video/mp4" ? "mov" : "matroska",
            .. (format == "video/mp4" ? new[] { "-enable_drefs", "0", "-use_absolute_path", "0" } : Array.Empty<string>()),
            "-i", input, "-map", "0:v:0", "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-filter_threads", "1", "-vf", portrait
                ? "scale=w='max(2,trunc(min(720,1280*dar)/2)*2)':h='max(2,trunc(min(1280,720/dar)/2)*2)':in_color_matrix=auto:out_color_matrix=bt709:out_range=tv,setsar=1,pad=720:1280:(ow-iw)/2:(oh-ih)/2,fps=24"
                : "scale=w='max(2,trunc(min(1280,720*dar)/2)*2)':h='max(2,trunc(min(720,1280/dar)/2)*2)':in_color_matrix=auto:out_color_matrix=bt709:out_range=tv,setsar=1,pad=1280:720:(ow-iw)/2:(oh-ih)/2,fps=24",
            "-t", "21", "-threads", "2", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-color_range", "tv", "-colorspace", "bt709",
            "-crf", "23", "-maxrate", "4M", "-bufsize", "8M", "-fs", "16777216", "-f", "mp4", output];

    private static IReadOnlyList<string> HoldLastFrameArgs(string input, string output, int frames) =>
        DerivedClipArgs(input, output, "tpad=stop_mode=clone:stop=" + frames.ToString(CultureInfo.InvariantCulture));

    private static IReadOnlyList<string> DerivedClipArgs(string input, string output, string fixedFilter) =>
        [.. CommonArgs, "-max_pixels", "2073600", "-threads", "2", "-f", "mov", "-enable_drefs", "0", "-use_absolute_path", "0",
            "-i", input, "-map", "0:v:0", "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-filter_threads", "1", "-vf", fixedFilter,
            "-threads", "2", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p",
            "-color_range", "tv", "-colorspace", "bt709", "-crf", "23", "-maxrate", "4M", "-bufsize", "8M",
            "-fs", "16777216", "-f", "mp4", output];

    internal static string BuildFadeJoinFilter(int frames, bool fadeIn, bool fadeOut)
    {
        const int fadeFrames = 4;
        if ((!fadeIn && !fadeOut) || frames < 1 + (fadeIn ? fadeFrames : 0) + (fadeOut ? fadeFrames : 0))
            throw new StoryFadeJoinTooShortException();
        string end = FormattableString.Invariant($"fade=t=out:s={frames - fadeFrames - 1}:n={fadeFrames}:color=black");
        const string start = "fade=t=in:s=0:n=4:color=black";
        return fadeIn ? (fadeOut ? start + "," + end : start) : end;
    }

    private static IReadOnlyList<string> ConcatArgs(string output) =>
        [.. CommonArgs, "-f", "concat", "-safe", "1", "-i", "clips.ffconcat", "-map", "0:v:0",
            "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", "-c:v", "copy",
            "-fs", "134217728", "-movflags", "+faststart", "-f", "mp4", output];

    internal static IReadOnlyList<string> ResampleNarrationArgs(string audio, string pcm, int frames) =>
        [.. CommonArgs, "-f", "wav", "-i", audio, "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1",
            "-map_chapters", "-1", "-filter_threads", "1",
            "-af", "aresample=48000,apad,atrim=end_sample=" + frames.ToString(CultureInfo.InvariantCulture),
            "-ar", "48000", "-ac", "2", "-threads", "1", "-c:a", "pcm_s16le", "-fs", "4000000", "-f", "s16le", pcm];

    // Assemble the PCM timeline first and encode once. Per-scene AAC priming can
    // cause overlapping timestamps when directly concatenating encoded audio.
    internal static IReadOnlyList<string> NarratedConcatArgs(string pcm, string output) =>
        [.. CommonArgs, "-f", "concat", "-safe", "1", "-i", "clips.ffconcat",
            "-protocol_whitelist", "file", "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", pcm,
            "-map", "0:v:0", "-map", "1:a:0", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-c:v", "copy", "-c:a", "aac", "-b:a", "128k", "-threads", "1",
            "-fs", "134217728", "-movflags", "+faststart", "-f", "mp4", output];

    internal static async Task<long> RunAsync(string binary, string work, IReadOnlyList<string> args,
        ProgressMetric metric, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = binary, WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows() && Path.GetDirectoryName(Environment.SystemDirectory) is { } systemRoot)
            start.Environment["SystemRoot"] = systemRoot;
        foreach (string arg in args) start.ArgumentList.Add(arg);
        var process = new Process { StartInfo = start };
        GamingChildLease owned;
        try { owned = GamingChildGate.StartOwned(process, ct); }
        catch { process.Dispose(); throw; }
        bool ownershipTransferred = false;
        Task<long>? progress = null;
        Task? stderr = null;
        try
        {
            if (OperatingSystem.IsWindows() && !ChildProcessJob.Assign(process))
                throw new InvalidOperationException("The encoder could not be tied to the Core process lifetime.");
            process.StandardInput.Close();
            progress = ReadProgressAsync(process.StandardOutput, metric, owned.Token);
            stderr = DrainAsync(process.StandardError, owned.Token);
            await process.WaitForExitAsync(owned.Token).ConfigureAwait(false);
            long duration = await progress.ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            owned.ThrowIfGamingInterrupted();
            if (process.ExitCode != 0)
                throw new InvalidDataException("PaRuX could not process a story clip with its managed FFmpeg.");
            return duration;
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                }
                if (!process.HasExited)
                {
                    if (progress != null && stderr != null)
                        _ = Task.WhenAll(progress, stderr).ContinueWith(task => _ = task.Exception,
                            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    ownershipTransferred = true;
                    throw new StoryEncoderStillRunningException(process, owned);
                }
                if (progress != null && stderr != null)
                    try { await Task.WhenAll(progress, stderr).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    owned.Dispose();
                    process.Dispose();
                }
            }
        }
    }

    private static async Task DrainAsync(StreamReader text, CancellationToken ct)
    {
        char[] buffer = new char[1024];
        while (await text.ReadAsync(buffer, ct).ConfigureAwait(false) != 0) { }
    }

    private static long FrameDurationUs(int frames) => (frames * 1_000_000L + 12) / 24;

    internal static async Task<long> ReadProgressAsync(StreamReader text, ProgressMetric metric, CancellationToken ct)
    {
        long latest = 0;
        int? blockFrames = null;
        int terminalFrames = 0;
        bool visual = metric != ProgressMetric.OutTime;
        bool ended = false, invalidFrame = false, malformedProgress = false;
        // FFmpeg controls this progress pipe, not filenames or user strings. Bound retained line memory anyway.
        char[] buffer = new char[1024];
        var line = new StringBuilder(128);
        bool oversized = false;
        while (true)
        {
            int read = await text.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            for (int i = 0; i < read; i++)
            {
                char ch = buffer[i];
                if (ch == '\n')
                {
                    if (!oversized)
                    {
                        string value = line.ToString().TrimEnd('\r');
                        if (value.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                            long.TryParse(value.AsSpan(12), NumberStyles.None, CultureInfo.InvariantCulture, out long us))
                            latest = us;
                        if (visual && value.Length != 0)
                        {
                            if (ended) malformedProgress = true;
                            else if (value.StartsWith("frame=", StringComparison.Ordinal))
                            {
                                if (blockFrames.HasValue
                                    || !int.TryParse(value.AsSpan(6).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seen))
                                    invalidFrame = true;
                                else blockFrames = seen;
                            }
                            else if (value.StartsWith("progress=", StringComparison.Ordinal))
                            {
                                if (value == "progress=end")
                                {
                                    ended = true;
                                    if (!invalidFrame) terminalFrames = blockFrames ?? 0;
                                }
                                else if (value != "progress=continue") malformedProgress = true;

                                // Earlier blocks are useful for progress, never for final evidence.
                                blockFrames = null;
                                invalidFrame = false;
                            }
                        }
                    }
                    else if (visual)
                    {
                        if (ended || line.ToString().StartsWith("progress=", StringComparison.Ordinal))
                            malformedProgress = true;
                        else if (line.ToString().StartsWith("frame=", StringComparison.Ordinal))
                            invalidFrame = true;
                    }
                    oversized = false;
                    line.Clear();
                }
                else if (line.Length < 128) line.Append(ch);
                else oversized = true;
            }
        }
        // Normalization emits 24 fps and concatenation copies those frames. FFmpeg
        // out_time_us can omit the B-frame delay on every clip or track the audio mux
        // clock, neither of which describes the assembled visual timeline.
        if (visual)
        {
            int maximumFrames = 21 * 24 * (metric == ProgressMetric.StoryFramesAt24Fps
                ? StoryClipProvenance.MaximumClips : 1);
            return ended && !malformedProgress && line.Length == 0 && terminalFrames > 0 && terminalFrames <= maximumFrames
                ? FrameDurationUs(terminalFrames) : 0;
        }
        return latest;
    }
}

internal sealed class StoryAssemblyOutput : IDisposable
{
    private readonly FileStream _file;
    private readonly byte[] _digest;
    private readonly Action<string?>? _release;
    private int _transferring;
    private int _disposed;

    private StoryAssemblyOutput(string workspace, FileStream file, long sizeBytes, long durationMicroseconds,
        byte[] digest, Action<string?>? release)
    {
        Workspace = workspace;
        _file = file;
        SizeBytes = sizeBytes;
        DurationMicroseconds = durationMicroseconds;
        _digest = digest;
        _release = release;
    }

    internal string Workspace { get; }
    internal long SizeBytes { get; }
    internal long DurationMicroseconds { get; }
    internal string Sha256 => Convert.ToHexString(_digest);

    internal static async Task<StoryAssemblyOutput> BindAsync(string workspace, long cap, long durationMicroseconds,
        Action<string?>? release, CancellationToken ct, bool portrait = false, bool narrated = false,
        bool holdNarration = false, int? exactSilentFrames = null)
    {
        StoryClipAssembler.RefuseRedirects(workspace, allowMissing: false);
        string path = Path.Combine(workspace, "story.mp4");
        FileStream file = OpenRegularReadHandle(path);
        bool retained = false;
        try
        {
            // The final artifact is identified by this handle, not by the filename. On Windows the handle
            // denies write/delete sharing and was opened without following a reparse point.
            StoryClipAssembler.RefuseRedirects(workspace, allowMissing: false);
            // Require complete framing on the same retained handle used for
            // the digest and delivery. Encoder progress alone is not proof.
            long size = await StoryClipAssembler.RequireBoundedMp4Async(file, cap, ct, exactSilentFrames).ConfigureAwait(false);
            if (portrait || holdNarration)
                await CompleteMp4Envelope.RequireCompleteAsync(file, ct, requireNarration: narrated, requirePortraitCanvas: portrait)
                    .ConfigureAwait(false);
            byte[] digest = await ReadAndHashAsync(file, size, null, ct).ConfigureAwait(false);
            var output = new StoryAssemblyOutput(workspace, file, size, durationMicroseconds, digest, release);
            retained = true;
            return output;
        }
        finally
        {
            if (!retained) await file.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async Task TransferAsync(Stream output, Action verified, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _transferring, 1) != 0)
            throw new InvalidOperationException("The story output already has a delivery.");

        // Reconfirm the previously captured digest from the retained handle before starting any response.
        // The transferred stream is hashed again; an incomplete or changed copy is never a successful delivery.
        if (!CryptographicOperations.FixedTimeEquals(await ReadAndHashAsync(_file, SizeBytes, null, ct).ConfigureAwait(false), _digest))
            throw new InvalidDataException("The assembled story changed before delivery.");
        ct.ThrowIfCancellationRequested();
        verified();
        if (!CryptographicOperations.FixedTimeEquals(await ReadAndHashAsync(_file, SizeBytes, output, ct).ConfigureAwait(false), _digest))
            throw new InvalidDataException("The assembled story changed during delivery.");
    }

    private static async Task<byte[]> ReadAndHashAsync(FileStream file, long size, Stream? destination, CancellationToken ct)
    {
        if (file.Length != size) throw new InvalidDataException("The assembled story size changed.");
        file.Position = 0;
        byte[] buffer = new byte[64 * 1024];
        await file.ReadExactlyAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
        if (!buffer.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            throw new InvalidDataException("The generated story output is not MP4.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(buffer.AsSpan(0, 12));
        if (destination != null) await destination.WriteAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
        long remaining = size - 12;
        while (remaining > 0)
        {
            int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
            if (read == 0) throw new InvalidDataException("The assembled story was truncated.");
            hash.AppendData(buffer.AsSpan(0, read));
            if (destination != null) await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
        if (await file.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The assembled story grew during verification.");
        return hash.GetHashAndReset();
    }

    private static FileStream OpenRegularReadHandle(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // The production encoder is Windows x64 only. Keep the fixture path fail-closed for existing symlinks.
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("The generated story output is not an ordinary file.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        const uint genericRead = 0x80000000, shareRead = 1, openExisting = 3;
        const uint openReparsePoint = 0x00200000, overlapped = 0x40000000, sequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFileW(path, genericRead, shareRead, IntPtr.Zero, openExisting,
            openReparsePoint | overlapped | sequentialScan, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || GetFileType(handle) != 1
                || !GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out FileAttributeTagInfo info, 8)
                || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("The generated story output is not an ordinary local file.");
            FileStream file = new(handle, FileAccess.Read, 64 * 1024, isAsync: true);
            handle = null!; // FileStream now owns the handle.
            return file;
        }
        finally { handle?.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileAttributeTagInfo information, uint bufferSize);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _file.Dispose(); }
        finally
        {
            bool removed = RemoveWorkspace(Workspace);
            _release?.Invoke(removed ? null : Workspace);
        }
    }

    internal static bool RemoveWorkspace(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal sealed class StoryRuntimeUnavailableException() : InvalidOperationException("The verified PaRuX-managed FFmpeg is unavailable.");

internal sealed class StoryEncoderStillRunningException(Process process, GamingChildLease owned)
    : IOException("The local encoder did not confirm termination.")
{
    internal Process Process { get; } = process;
    internal GamingChildLease Owned { get; } = owned;
}

internal sealed class StoryFadeJoinTooShortException : Exception;
