using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalStoryFfmpegFactAttribute : FactAttribute
{
    internal const string Encoder = "/usr/bin/ffmpeg";
    internal const string Probe = "/usr/bin/ffprobe";
    public LocalStoryFfmpegFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PARUX_TEST_NARRATION_FFMPEG") != "1"
            || !File.Exists(Encoder) || !File.Exists(Probe))
            Skip = "The opt-in synthetic Linux FFmpeg and ffprobe fixture is not enabled.";
    }
}

public sealed class StoryNarrationTrackTests
{
    private static StoryClipCheckRequest Selection()
    {
        string NewId() => Guid.NewGuid().ToString("N");
        string digest = new('A', 64);
        return new(NewId(), [new(NewId(), NewId(), digest, digest), new(NewId(), NewId(), digest, digest)]);
    }

    private static StoryNarrationClipInput Track(StoryClipCheckRequest selection, int frames = 6000)
    {
        byte[] wav = new byte[44 + frames * 2];
        "RIFF"u8.CopyTo(wav);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), (uint)wav.Length - 8);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), 24000);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), 48000);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), (uint)frames * 2);
        for (int i = 0; i < frames; i++)
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2), (short)(1000 * Math.Sin(i * (Math.PI / 30))));
        return new(selection.Clips[0].RevisionId, Convert.ToHexString(SHA256.HashData(wav)), wav);
    }

    [Fact]
    public void Only_exact_canonical_bytes_for_a_scoped_revision_are_admitted()
    {
        StoryClipCheckRequest selection = Selection();
        var input = Track(selection);
        Assert.NotNull(StoryNarrationTrack.Admit(new(selection, [input])));
        Assert.Null(StoryNarrationTrack.Admit(new(selection, [])));
        Assert.Null(StoryNarrationTrack.Admit(new(selection, [input, input])));
        Assert.Null(StoryNarrationTrack.Admit(new(selection, [input with { RevisionId = Guid.NewGuid().ToString("N") }])));
        Assert.Null(StoryNarrationTrack.Admit(new(selection, [input with { Sha256 = new('0', 64) }])));
        Assert.Null(StoryNarrationTrack.Admit(new(selection, [input with { Wave = [.. input.Wave, 0] }])));
        Assert.Null(StoryNarrationTrack.Admit(new(selection, [Track(selection, 480000),
            Track(selection, 480000) with { RevisionId = selection.Clips[1].RevisionId, Wave = new byte[StoryCanonicalPcm.MaximumBytes] }])));
    }

    [Fact]
    public async Task An_overlong_voice_never_invokes_an_encoder_and_missing_voice_has_exact_silence()
    {
        StoryClipCheckRequest selection = Selection();
        var track = StoryNarrationTrack.Admit(new(selection, [Track(selection)]))!;
        var unexpected = new Func<string, string, int, CancellationToken, Task>((_, _, _, _) =>
            throw new InvalidOperationException("No resampling should be called."));
        using var pcm = new MemoryStream();
        await Assert.ThrowsAsync<StoryNarrationTooLongException>(() => track.AppendSceneAsync(
            0, 0, 200_000, string.Empty, pcm, unexpected, default));
        Assert.Empty(pcm.ToArray());
        await track.AppendSceneAsync(1, 200_000, 500_000, string.Empty, pcm, unexpected, default);
        Assert.Equal(96_000, pcm.Length);
        Assert.All(pcm.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Rounding_absolute_frame_boundaries_does_not_accumulate_scene_drift()
    {
        const long scene = 1_000_011;
        int merged = 0;
        for (int i = 0; i < 12; i++)
            merged += StoryNarrationTrack.SceneFrameCount(i * scene, scene);
        Assert.Equal((12 * scene * StoryNarrationTrack.Rate + 500_000) / 1_000_000, merged);
    }

    [LocalStoryFfmpegFact]
    public async Task Small_real_linux_montage_has_one_aac_track_at_the_ordered_video_duration()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-narrated-fixture-");
        try
        {
            string media = Directory.CreateDirectory(Path.Combine(root.FullName, "media")).FullName;
            string scratch = Path.Combine(root.FullName, "scratch");
            await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, media,
                "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1", "-f", "lavfi", "-i",
                "color=c=black:s=320x180:r=24", "-t", "0.5", "-an", "-c:v", "libx264", "-threads", "1", "scene.mp4");
            string first = Path.Combine(media, "scene.mp4");
            string second = Path.Combine(media, "second.mp4");
            File.Copy(first, second);
            byte[] original = await File.ReadAllBytesAsync(first);
            string hash = Convert.ToHexString(SHA256.HashData(original));
            StoryClipCheckRequest selection = Selection();
            var narrated = StoryNarrationTrack.Admit(new(selection, [Track(selection)]))!;
            var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(
                new(LocalStoryFfmpegFactAttribute.Encoder)), StoryClipAssembler.RunAsync);
            StoryCoreOutput[] outputs = [new(first, "video/mp4", original.Length, hash),
                new(second, "video/mp4", original.Length, hash)];
            string observed = Path.Combine(root.FullName, "observed.mp4");
            using (StoryAssemblyOutput result = await assembler.AssembleAsync(outputs, media, scratch, default, narrated))
            {
                await using var saved = File.Create(observed);
                await result.TransferAsync(saved, static () => { }, default);
                Assert.Single(Directory.GetFiles(result.Workspace));
            }

            using JsonDocument probe = JsonDocument.Parse(await RunProgramAsync(LocalStoryFfmpegFactAttribute.Probe, root.FullName,
                "-v", "error", "-show_entries", "stream=codec_type,codec_name,duration,sample_rate,channels",
                "-of", "json", "observed.mp4"));
            JsonElement[] streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            Assert.Equal(new[] { "video", "audio" }, streams.Select(s => s.GetProperty("codec_type").GetString()).ToArray());
            JsonElement audio = streams[1];
            Assert.Equal("aac", audio.GetProperty("codec_name").GetString());
            Assert.Equal("48000", audio.GetProperty("sample_rate").GetString());
            Assert.Equal(2, audio.GetProperty("channels").GetInt32());
            Assert.InRange(double.Parse(audio.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture), 0.95, 1.05);
            Assert.InRange(double.Parse(streams[0].GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture), 0.95, 1.05);
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
        }
        finally { root.Delete(recursive: true); }
    }

    [LocalStoryFfmpegFact]
    public async Task Silent_montage_uses_exact_video_frames_instead_of_accumulated_encoder_progress()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-silent-timeline-fixture-");
        try
        {
            string media = Directory.CreateDirectory(Path.Combine(root.FullName, "media")).FullName;
            string scratch = Path.Combine(root.FullName, "scratch");
            await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, media,
                "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                "-f", "lavfi", "-i", "color=c=black:s=320x180:r=24:d=0.5",
                "-an", "-c:v", "libx264", "-threads", "1", "fixture.mp4");
            string original = Path.Combine(media, "fixture.mp4");
            byte[] bytes = await File.ReadAllBytesAsync(original);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            var sources = new List<StoryCoreOutput>();
            for (int i = 0; i < 6; i++)
            {
                string copy = Path.Combine(media, "scene-" + i + ".mp4");
                File.Copy(original, copy);
                sources.Add(new(copy, "video/mp4", bytes.Length, hash));
            }
            var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(
                new(LocalStoryFfmpegFactAttribute.Encoder)), StoryClipAssembler.RunAsync);
            const string observed = "silent.mp4";
            using (StoryAssemblyOutput result = await assembler.AssembleAsync(sources, media, scratch, default))
            {
                Assert.Equal(3_000_000L, result.DurationMicroseconds);
                await using var saved = File.Create(Path.Combine(root.FullName, observed));
                await result.TransferAsync(saved, static () => { }, default);
            }
            using JsonDocument probe = JsonDocument.Parse(await RunProgramAsync(LocalStoryFfmpegFactAttribute.Probe,
                root.FullName, "-v", "error", "-count_frames", "-show_entries",
                "stream=codec_type,nb_read_frames,duration", "-of", "json", observed));
            JsonElement video = Assert.Single(probe.RootElement.GetProperty("streams").EnumerateArray());
            Assert.Equal("video", video.GetProperty("codec_type").GetString());
            Assert.Equal("72", video.GetProperty("nb_read_frames").GetString());
            Assert.Equal(3.0, double.Parse(video.GetProperty("duration").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture));
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
        }
        finally { root.Delete(recursive: true); }
    }

    [LocalStoryFfmpegFact]
    public async Task Montage_preserves_the_displayed_shape_of_wide_and_narrow_anamorphic_clips()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-anamorphic-fixture-");
        try
        {
            string media = Directory.CreateDirectory(Path.Combine(root.FullName, "media")).FullName;
            string scratch = Path.Combine(root.FullName, "scratch");
            var sources = new List<StoryCoreOutput>();
            foreach ((string name, string sar) in new[] { ("wide.mp4", "2/1"), ("narrow.mp4", "1/2") })
            {
                await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, media,
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                    "-f", "lavfi", "-i", "color=c=white:s=320x180:r=24:d=0.5",
                    "-vf", $"setsar={sar}", "-an", "-c:v", "libx264", "-threads", "1", name);
                string source = Path.Combine(media, name);
                byte[] bytes = await File.ReadAllBytesAsync(source);
                sources.Add(new(source, "video/mp4", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
            }

            var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(
                new(LocalStoryFfmpegFactAttribute.Encoder)), StoryClipAssembler.RunAsync);
            const string observed = "anamorphic.mp4";
            using (StoryAssemblyOutput result = await assembler.AssembleAsync(sources, media, scratch, default))
            {
                await using var saved = File.Create(Path.Combine(root.FullName, observed));
                await result.TransferAsync(saved, static () => { }, default);
            }

            using JsonDocument probe = JsonDocument.Parse(await RunProgramAsync(LocalStoryFfmpegFactAttribute.Probe,
                root.FullName, "-v", "error", "-show_entries", "stream=width,height,sample_aspect_ratio",
                "-of", "json", observed));
            JsonElement video = Assert.Single(probe.RootElement.GetProperty("streams").EnumerateArray());
            Assert.Equal(1280, video.GetProperty("width").GetInt32());
            Assert.Equal(720, video.GetProperty("height").GetInt32());
            Assert.Equal("1:1", video.GetProperty("sample_aspect_ratio").GetString());
            async Task<double> Sample(int frame, int x, int y)
            {
                const string key = "lavfi.signalstats.YAVG=";
                string output = await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, root.FullName,
                    "-v", "error", "-nostdin", "-threads", "1", "-i", observed, "-filter_threads", "1", "-vf",
                    $"select=eq(n\\,{frame}),crop=2:2:{x}:{y},signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-",
                    "-frames:v", "1", "-f", "null", "-");
                string sample = Assert.Single(output.Split('\n').Where(line => line.StartsWith(key, StringComparison.Ordinal)));
                return double.Parse(sample[key.Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
            Assert.InRange(await Sample(1, 640, 100), 0, 30); // 2:1 SAR: top letterbox
            Assert.InRange(await Sample(1, 100, 360), 210, 255);
            Assert.InRange(await Sample(13, 100, 360), 0, 30); // 1:2 SAR: left pillarbox
            Assert.InRange(await Sample(13, 640, 100), 210, 255);
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
        }
        finally { root.Delete(recursive: true); }
    }

    [LocalStoryFfmpegFact]
    public async Task Montage_uses_one_limited_range_for_full_and_limited_source_clips()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-mixed-range-fixture-");
        try
        {
            string media = Directory.CreateDirectory(Path.Combine(root.FullName, "media")).FullName;
            string scratch = Path.Combine(root.FullName, "scratch");
            var sources = new List<StoryCoreOutput>();
            foreach ((string name, string range) in new[] { ("full.mp4", "pc"), ("limited.mp4", "tv") })
            {
                await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, media,
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                    "-f", "lavfi", "-i", "color=c=white:s=320x180:r=24:d=0.5",
                    "-vf", $"scale=out_range={range},setsar=2/1", "-color_range", range, "-an",
                    "-c:v", "libx264", "-threads", "1", name);
                string source = Path.Combine(media, name);
                byte[] bytes = await File.ReadAllBytesAsync(source);
                sources.Add(new(source, "video/mp4", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
            }

            var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(
                new(LocalStoryFfmpegFactAttribute.Encoder)), StoryClipAssembler.RunAsync);
            const string observed = "range.mp4";
            using (StoryAssemblyOutput result = await assembler.AssembleAsync(sources, media, scratch, default))
            {
                Assert.Equal(1_000_000L, result.DurationMicroseconds);
                await using var saved = File.Create(Path.Combine(root.FullName, observed));
                await result.TransferAsync(saved, static () => { }, default);
            }

            using JsonDocument probe = JsonDocument.Parse(await RunProgramAsync(LocalStoryFfmpegFactAttribute.Probe,
                root.FullName, "-v", "error", "-select_streams", "v:0", "-show_frames", "-show_entries",
                "frame=color_range", "-of", "json", observed));
            JsonElement.ArrayEnumerator frames = probe.RootElement.GetProperty("frames").EnumerateArray();
            Assert.Equal(24, frames.Count());
            Assert.All(frames, frame => Assert.Contains(frame.TryGetProperty("color_range", out var value) ? value.GetString() : "unknown", new[] { "tv", "unknown" }));
            foreach (int frame in new[] { 1, 13 })
            {
                const string key = "lavfi.signalstats.YAVG=";
                async Task<double> Sample(int y)
                {
                    string output = await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, root.FullName,
                        "-v", "error", "-nostdin", "-threads", "1", "-i", observed, "-filter_threads", "1", "-vf",
                        $"select=eq(n\\,{frame}),crop=2:2:640:{y},signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-",
                        "-frames:v", "1", "-f", "null", "-");
                    string sample = Assert.Single(output.Split('\n').Where(line => line.StartsWith(key, StringComparison.Ordinal)));
                    return double.Parse(sample[key.Length..], System.Globalization.CultureInfo.InvariantCulture);
                }
                Assert.InRange(await Sample(100), 15, 17); // limited black in the letterbox
                Assert.InRange(await Sample(360), 234, 236); // limited reference white in the scene
            }
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
        }
        finally { root.Delete(recursive: true); }
    }

    [LocalStoryFfmpegFact]
    public async Task Montage_converts_mixed_source_yuv_matrices_to_one_bt709_matrix()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-mixed-matrix-fixture-");
        try
        {
            string media = Directory.CreateDirectory(Path.Combine(root.FullName, "media")).FullName;
            string scratch = Path.Combine(root.FullName, "scratch");
            var sources = new List<StoryCoreOutput>();
            foreach ((string name, string matrix, string label) in new[]
                { ("legacy.mp4", "bt601", "smpte170m"), ("hd.mp4", "bt709", "bt709") })
            {
                await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, media,
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                    "-f", "lavfi", "-i", "color=c=red:s=320x180:r=24:d=0.5",
                    "-filter_threads", "1", "-vf", $"scale=in_color_matrix=bt601:out_color_matrix={matrix},setsar=1",
                    "-colorspace", label, "-color_range", "tv", "-an",
                    "-c:v", "libx264", "-threads", "1", name);
                string source = Path.Combine(media, name);
                byte[] bytes = await File.ReadAllBytesAsync(source);
                sources.Add(new(source, "video/mp4", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
            }

            var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(
                new(LocalStoryFfmpegFactAttribute.Encoder)), StoryClipAssembler.RunAsync);
            const string observed = "matrix.mp4";
            using (StoryAssemblyOutput result = await assembler.AssembleAsync(sources, media, scratch, default))
            {
                Assert.Equal(1_000_000L, result.DurationMicroseconds);
                await using var saved = File.Create(Path.Combine(root.FullName, observed));
                await result.TransferAsync(saved, static () => { }, default);
            }

            using JsonDocument probe = JsonDocument.Parse(await RunProgramAsync(LocalStoryFfmpegFactAttribute.Probe,
                root.FullName, "-v", "error", "-select_streams", "v:0", "-show_frames", "-show_entries",
                "frame=color_space", "-of", "json", observed));
            JsonElement.ArrayEnumerator frames = probe.RootElement.GetProperty("frames").EnumerateArray();
            Assert.Equal(24, frames.Count());
            Assert.All(frames, frame => Assert.Equal("bt709", frame.GetProperty("color_space").GetString()));
            foreach (int frame in new[] { 1, 13 })
            {
                const string key = "lavfi.signalstats.YAVG=";
                string output = await RunProgramAsync(LocalStoryFfmpegFactAttribute.Encoder, root.FullName,
                    "-v", "error", "-nostdin", "-threads", "1", "-i", observed, "-filter_threads", "1", "-vf",
                    $"select=eq(n\\,{frame}),crop=2:2:640:360,signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-",
                    "-frames:v", "1", "-f", "null", "-");
                string sample = Assert.Single(output.Split('\n').Where(line => line.StartsWith(key, StringComparison.Ordinal)));
                double luma = double.Parse(sample[key.Length..], System.Globalization.CultureInfo.InvariantCulture);
                Assert.InRange(luma, 60, 65); // red in BT.709 is near 63, not the BT.601 value near 81.
            }
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<string> RunProgramAsync(string program, string cwd, params string[] args)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(program) {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        foreach (string argument in args) process.StartInfo.ArgumentList.Add(argument);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }
}
