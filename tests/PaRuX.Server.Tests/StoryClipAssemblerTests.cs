using System.IO.Compression;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryClipAssemblerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-story-assembly-");
    // Complete top-level framing, deliberately not a playable video.
    private static readonly byte[] Mp4 = Convert.FromHexString(
        "000000106674797069736F6D00000000000000106D6F6F760000000000000000000000096D64617401");

    [Fact]
    public async Task Private_staged_bytes_and_safe_concat_follow_receipt_order_without_user_paths()
    {
        string media = Directory.CreateDirectory(Path.Combine(_root.FullName, "media")).FullName;
        string scratch = Path.Combine(_root.FullName, "scratch");
        StoryCoreOutput first = Clip(media, "a'first.mp4", 1);
        StoryCoreOutput second = Clip(media, "second.mp4", 2);
        var staged = new List<byte>();
        List<string[]> arguments = [];
        var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(new("verified-runtime")),
            (_, work, args, _) =>
            {
                arguments.Add(args.ToArray());
                Assert.Contains("-protocol_whitelist", args);
                Assert.Equal("file", args.ToList()[args.ToList().IndexOf("-protocol_whitelist") + 1]);
                if (args[^1] != "story.mp4")
                    staged.Add(File.ReadAllBytes(Path.Combine(work, args.ToList()[args.ToList().IndexOf("-i") + 1]))[^1]);
                else
                {
                    Assert.Equal("ffconcat version 1.0\nfile clip-01.mp4\nfile clip-02.mp4\n",
                        File.ReadAllText(Path.Combine(work, "clips.ffconcat")));
                    Assert.Equal("1", args.ToList()[args.ToList().IndexOf("-safe") + 1]);
                }
                File.WriteAllBytes(Path.Combine(work, args[^1]), Mp4);
                return Task.FromResult(args[^1] == "story.mp4" ? 2_000_000L : 1_000_000L);
            });

        string workspace;
        using (StoryAssemblyOutput result = await assembler.AssembleAsync([second, first], media, scratch, default))
        {
            workspace = result.Workspace;
            Assert.Equal(new byte[] { 2, 1 }, staged);
            Assert.Equal(3, arguments.Count);
            Assert.All(arguments.SelectMany(a => a), arg => Assert.DoesNotContain(_root.FullName, arg));
            using var copy = new MemoryStream();
            await result.TransferAsync(copy, static () => { }, default);
            Assert.Equal(Mp4, copy.ToArray());
            Assert.Single(Directory.GetFiles(workspace));
        }
        Assert.False(Directory.Exists(workspace));
    }

    [Fact]
    public async Task Changed_bytes_and_cancellation_never_leave_publishable_output()
    {
        string media = Directory.CreateDirectory(Path.Combine(_root.FullName, "media")).FullName;
        string scratch = Path.Combine(_root.FullName, "scratch");
        StoryCoreOutput changed = Clip(media, "changed.mp4", 1);
        File.WriteAllBytes(changed.Path, [.. Mp4[..^1], 2]);
        var forbidden = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(new("verified-runtime")),
            (_, _, _, _) => throw new InvalidOperationException("FFmpeg must not see the changed clip."));
        await Assert.ThrowsAsync<InvalidDataException>(() => forbidden.AssembleAsync([changed], media, scratch, default));
        Assert.Empty(Directory.GetFileSystemEntries(scratch));

        StoryCoreOutput valid = Clip(media, "valid.mp4", 1);
        using var cts = new CancellationTokenSource();
        var stopped = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(new("verified-runtime")),
            (_, work, args, ct) =>
            {
                File.WriteAllBytes(Path.Combine(work, args[^1]), Mp4);
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(1_000_000L);
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.AssembleAsync([valid], media, scratch, cts.Token));
        Assert.Empty(Directory.GetFileSystemEntries(scratch));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Complete_encoder_progress_does_not_admit_incomplete_scene_or_final_output(
        bool final, bool truncatedTail)
    {
        string media = Directory.CreateDirectory(Path.Combine(_root.FullName, "media")).FullName;
        string scratch = Path.Combine(_root.FullName, "scratch");
        var clip = Clip(media, "one.mp4", 1);
        byte[] original = File.ReadAllBytes(clip.Path);
        byte[] partial = truncatedTail ? Mp4[..^1] : Mp4[..16];
        int concatCalls = 0;
        var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(new("fixture-runtime")),
            (_, work, args, _) =>
            {
                bool concatenating = args[^1] == "story.mp4";
                if (concatenating) concatCalls++;
                File.WriteAllBytes(Path.Combine(work, args[^1]), concatenating == final ? partial : Mp4);
                return Task.FromResult(1_000_000L);
            });

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            using StoryAssemblyOutput unavailable = await assembler.AssembleAsync([clip], media, scratch, default);
        });
        Assert.Equal(final ? 1 : 0, concatCalls);
        Assert.Equal(original, File.ReadAllBytes(clip.Path));
        Assert.Empty(Directory.GetFileSystemEntries(scratch));
    }

    [Fact]
    public void Reviewed_release_pin_matches_the_official_x64_wheel_and_record()
    {
        StoryWheelPin pin = StoryManagedFfmpeg.Release;
        Assert.Equal("imageio_ffmpeg-0.8.2-py3-none-win_amd64.whl", StoryEncoderRelease.PackageName);
        Assert.Equal(38_893_844, pin.PackageBytes);
        Assert.Equal("c5d528e1daa9c17c71d7a600c31e1a0983ca739a20dd014159b2b7431b0b1ea7", pin.PackageSha256);
        Assert.Equal("imageio_ffmpeg-0.8.2.dist-info/RECORD", pin.RecordMember);
        Assert.Equal("imageio_ffmpeg/binaries/ffmpeg-win-x86_64-v9.0.2.exe,sha256=MlYXPz-L_9ffEiJ8aK32gCXtsYMic6lTBoinux7Y7ew,105423872",
            MakeRecord(pin.BinaryMember, pin.BinarySha256, pin.BinaryBytes));
    }

    [Fact]
    public async Task Repinned_fixture_still_refuses_wrong_record_or_legacy_ffmpeg_member()
    {
        var incorrectRecord = FixtureWheel(recordHash: new string('0', 64));
        string path = Path.Combine(_root.FullName, "fixture.whl");
        await File.WriteAllBytesAsync(path, incorrectRecord.Archive);
        Assert.False(await StoryManagedFfmpeg.VerifyWheelAsync(path, incorrectRecord.Pin, default));

        var wrongMember = FixtureWheel(binaryMember: "imageio_ffmpeg/binaries/ffmpeg-win64-v4.2.2.exe");
        await File.WriteAllBytesAsync(path, wrongMember.Archive);
        Assert.False(await StoryManagedFfmpeg.VerifyWheelAsync(path, wrongMember.Pin, default));
    }

    [Fact]
    public async Task Offline_setup_accepts_only_the_story_pin_and_never_replaces_a_runtime()
    {
        string managed = Path.Combine(_root.FullName, "managed");
        var fixture = FixtureWheel();
        byte[] tampered = fixture.Archive.ToArray();
        tampered[^1]++;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryRuntimeProvisioner.ProvisionAsync(new MemoryStream(tampered), managed, fixture.Pin, default));
        Assert.Empty(Directory.GetFileSystemEntries(managed));
        Assert.True(await StoryRuntimeProvisioner.ProvisionAsync(new MemoryStream(fixture.Archive), managed, fixture.Pin, default));
        string installed = Path.Combine(managed, StoryRuntimeProvisioner.Version);
        string executable;
        using (StoryFfmpegLease? runtime = await StoryManagedFfmpeg.ResolveProvisionedAsync(installed, fixture.Pin, default))
        {
            Assert.NotNull(runtime);
            executable = runtime.Path;
            Assert.Equal(fixture.Binary, await File.ReadAllBytesAsync(executable));
        }
        Assert.False(await StoryRuntimeProvisioner.ProvisionAsync(new MemoryStream(fixture.Archive), managed, fixture.Pin, default));
        fixture.Binary[^1] = 1;
        await File.WriteAllBytesAsync(executable, fixture.Binary);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryRuntimeProvisioner.ProvisionAsync(new MemoryStream(fixture.Archive), managed, fixture.Pin, default));
        Assert.Equal(fixture.Binary, await File.ReadAllBytesAsync(executable));
        Assert.Null(await StoryManagedFfmpeg.ResolveProvisionedAsync(installed, fixture.Pin, default));
    }

    private static (byte[] Archive, byte[] Binary, StoryWheelPin Pin) FixtureWheel(string? binaryMember = null, string? recordHash = null)
    {
        byte[] binary = new byte[1024 * 1024];
        string hash = Convert.ToHexString(SHA256.HashData(binary));
        string entry = binaryMember ?? StoryEncoderRelease.BinaryMember;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (Stream stream = zip.CreateEntry(entry).Open()) stream.Write(binary);
            using var record = new StreamWriter(zip.CreateEntry(StoryEncoderRelease.RecordMember).Open());
            record.WriteLine(MakeRecord(entry, recordHash ?? hash, binary.LongLength));
        }
        byte[] bytes = buffer.ToArray();
        return (bytes, binary, new StoryWheelPin(bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)),
            StoryEncoderRelease.BinaryMember, StoryEncoderRelease.RecordMember, binary.LongLength, hash));
    }

    private static string MakeRecord(string member, string hexHash, long bytes) =>
        member + ",sha256=" + Convert.ToBase64String(Convert.FromHexString(hexHash)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        + "," + bytes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Owner_story_result_streams_exact_bytes_and_drops_private_workspace()
    {
        string workspace = Directory.CreateDirectory(Path.Combine(_root.FullName, "story-output")).FullName;
        string path = Path.Combine(workspace, "story.mp4");
        await File.WriteAllBytesAsync(path, Mp4);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        var output = await StoryAssemblyOutput.BindAsync(workspace, 1024, 1_000_000, null, default);
        await new StoryClipValidationEndpoints.CompletedStoryFile(output).ExecuteAsync(context);
        Assert.Equal(Mp4, buffer.ToArray());
        Assert.Equal(Mp4.LongLength, context.Response.ContentLength);
        Assert.Equal("video/mp4", context.Response.ContentType);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Mp4)), context.Response.Headers["X-PaRuX-Story-SHA256"].ToString());
        Assert.False(Directory.Exists(workspace));
    }

    [Fact]
    public async Task Delivery_retains_the_original_handle_even_if_its_name_is_replaced()
    {
        string workspace = Directory.CreateDirectory(Path.Combine(_root.FullName, "retained")).FullName;
        string path = Path.Combine(workspace, "story.mp4");
        await File.WriteAllBytesAsync(path, Mp4);
        using var output = await StoryAssemblyOutput.BindAsync(workspace, 1024, 1_000_000, null, default);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Mp4)), output.Sha256);
        string previous = Path.Combine(_root.FullName, "relocated.mp4");
        if (OperatingSystem.IsWindows())
            Assert.ThrowsAny<IOException>(() => File.Move(path, previous)); // no delete sharing
        else
        {
            File.Move(path, previous); // POSIX filename replacement must not affect the retained read handle.
            File.CreateSymbolicLink(path, previous + ".untrusted");
        }
        using var copy = new MemoryStream();
        await output.TransferAsync(copy, static () => { }, default);
        Assert.Equal(Mp4, copy.ToArray());
    }

    [Fact]
    public async Task Existing_symlink_and_same_length_content_tamper_are_rejected_before_delivery()
    {
        string workspace = Directory.CreateDirectory(Path.Combine(_root.FullName, "tampered")).FullName;
        string path = Path.Combine(workspace, "story.mp4");
        if (!OperatingSystem.IsWindows())
        {
            string target = Path.Combine(_root.FullName, "unrelated.mp4");
            await File.WriteAllBytesAsync(target, Mp4);
            File.CreateSymbolicLink(path, target);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                StoryAssemblyOutput.BindAsync(workspace, 1024, 1_000_000, null, default));
            File.Delete(path);
        }
        await File.WriteAllBytesAsync(path, Mp4);
        using var output = await StoryAssemblyOutput.BindAsync(workspace, 1024, 1_000_000, null, default);
        byte[] replacement = [.. Mp4[..^1], 2];
        if (OperatingSystem.IsWindows())
            Assert.ThrowsAny<IOException>(() => File.WriteAllBytes(path, replacement)); // no write sharing
        else
        {
            await File.WriteAllBytesAsync(path, replacement);
            using var copy = new MemoryStream();
            bool started = false;
            await Assert.ThrowsAsync<InvalidDataException>(() => output.TransferAsync(copy, () => started = true, default));
            Assert.False(started);
            Assert.Empty(copy.ToArray());
        }
    }

    [Fact]
    public async Task Live_response_keeps_single_output_admission_until_disconnect_and_cleanup()
    {
        string media = Directory.CreateDirectory(Path.Combine(_root.FullName, "media")).FullName;
        string scratch = Path.Combine(_root.FullName, "scratch");
        var clip = Clip(media, "clip.mp4", 1);
        var assembler = new StoryClipAssembler(_ => Task.FromResult<StoryFfmpegLease?>(new("verified-runtime")),
            (_, work, args, _) =>
            {
                File.WriteAllBytes(Path.Combine(work, args[^1]), Mp4);
                return Task.FromResult(1_000_000L);
            });
        StoryAssemblyOutput output = await assembler.AssembleAsync([clip], media, scratch, default);
        string workspace = output.Workspace;
        var body = new BlockedResponse();
        using var disconnect = new CancellationTokenSource();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestAborted = disconnect.Token };
        context.Response.Body = body;
        Task delivery = new StoryClipValidationEndpoints.CompletedStoryFile(output).ExecuteAsync(context);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Directory.Exists(workspace));
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.AssembleAsync([clip], media, scratch, default));
        disconnect.Cancel();
        await delivery.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Directory.Exists(workspace));

        using StoryAssemblyOutput second = await assembler.AssembleAsync([clip], media, scratch, default);
        var stalled = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        stalled.Response.Body = new BlockedResponse();
        await new StoryClipValidationEndpoints.CompletedStoryFile(second, TimeSpan.FromMilliseconds(50))
            .ExecuteAsync(stalled).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Directory.Exists(second.Workspace));
    }

    private sealed class BlockedResponse : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        }
    }

    private static StoryCoreOutput Clip(string media, string name, byte tag)
    {
        byte[] bytes = [.. Mp4[..^1], tag];
        string path = Path.Combine(media, name);
        File.WriteAllBytes(path, bytes);
        return new(path, "video/mp4", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
