using System.Buffers.Binary;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MusicFlacEnvelopeTests
{
    // Bitexact FFmpeg encoder output from a local 440 Hz, 8000 Hz mono sine and
    // 48000 Hz stereo silence. No bundled model or network fixture is required.
    private const string Mono = "ZkxhQwAAACICQAJAAADLAADLAfQA8AAAAZAilYmSioD/lQJDJEsQF/VvhAAADgYAAABmZm1wZWcAAAAA//h0CAABjyROAAAFawoyDcUPtg/NDgUKlOWZyr5sVL+vEHLfMMEs/x4AKZKJCgjFkMI5UWEwiyJrprlESQstd6YRhRIWS1fryiJEkVZDVqEwjAuF1zRhMsEYSksjEeXiiSFEpfTLKJEUIwjXMuKREURa+60iwUikxGEGSZKJCgjFkMI5UWEwiyJrprlESQstd6YRhRIWS1fryiJEkVZDVqEwjAuF1zRhMsEYSksjEeXiiSFEpfTLKJEUIwjXMuKREURa+60iwUiA5qQ=";
    private const string Stereo = "ZkxhQwAAACISABIAAAAOAAAQC7gC8AAALuB4PuPhuJFsgnNExHexQQOHhAAADgYAAABmZm1wZWcAAAAA//haGADWAAAAAAAABmb/+FoYAdEAAAAAAACRE//4ehgCCt/nAAAAAAAApZ8=";

    internal static byte[] RealMono() => Convert.FromBase64String(Mono);

    [Theory]
    [InlineData(false, 8000, 1, 400, 0.05)]
    [InlineData(true, 48000, 2, 12000, 0.25)]
    public void Encoder_produced_flac_reports_exact_declared_samples_not_the_request(bool stereo, int samplesPerSecond,
        int channels, int samples, double seconds)
    {
        byte[] source = Convert.FromBase64String(stereo ? Stereo : Mono);
        var info = GeneratedMusicFlac.Inspect(source);
        Assert.Equal(samplesPerSecond, info.SampleRate);
        Assert.Equal(channels, info.Channels);
        Assert.Equal(16, info.BitsPerSample);
        Assert.Equal(samples, info.TotalSamples);
        Assert.Equal(seconds, info.DeclaredDurationSeconds);
        Assert.Equal(Convert.FromBase64String(stereo ? Stereo : Mono), source);
    }

    [Theory]
    [InlineData("marker-only")]
    [InlineData("streaminfo-size")]
    [InlineData("missing-metadata-end")]
    [InlineData("truncated-metadata")]
    [InlineData("missing-audio-frame")]
    [InlineData("broken-frame-sync")]
    [InlineData("truncated-frame-footer")]
    [InlineData("altered-frame-byte")]
    [InlineData("zero-samples")]
    [InlineData("zero-rate")]
    [InlineData("impossible-duration")]
    [InlineData("mismatched-channels")]
    [InlineData("metadata-over-budget")]
    public void Misleading_or_incomplete_local_flac_envelopes_do_not_finish_a_music_result(string failure)
    {
        byte[] bytes = RealMono();
        int frame = 42 + 4 + 16; // STREAMINFO, then the fixture's single Vorbis-comment block.
        switch (failure)
        {
            case "marker-only": bytes = bytes[..4]; break;
            case "streaminfo-size": bytes[7] = 33; break;
            case "missing-metadata-end": bytes[42] &= 127; break;
            case "truncated-metadata": bytes[45] = 255; break;
            case "missing-audio-frame": bytes = bytes[..frame]; break;
            case "broken-frame-sync": bytes[frame] = 0; break;
            case "truncated-frame-footer": bytes = bytes[..^1]; break;
            case "altered-frame-byte": bytes[^4] ^= 0x20; break;
            case "zero-samples": WritePacked(current => current & ~0xFFFFFFFFFUL); break;
            case "zero-rate": WritePacked(current => current & ((1UL << 44) - 1)); break;
            case "impossible-duration": WritePacked(current => current | 0xFFFFFFFFFUL); break;
            case "mismatched-channels": WritePacked(current => current | (1UL << 41)); break;
            case "metadata-over-budget":
                var large = new byte[bytes.Length + 1024 * 1024];
                bytes.AsSpan(0, 42).CopyTo(large);
                large[42] = 0x81; // Last metadata block, a 1 MiB padding block.
                large[43] = 0x10;
                bytes.AsSpan(frame).CopyTo(large.AsSpan(46 + 1024 * 1024));
                bytes = large;
                break;
            default: throw new ArgumentOutOfRangeException(nameof(failure));
        }
        Assert.Throws<InvalidDataException>(() => GeneratedMusicFlac.Inspect(bytes));

        void WritePacked(Func<ulong, ulong> transform)
        {
            ulong current = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(18));
            BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(18), transform(current));
        }
    }

    [Fact]
    public void A_cancelled_music_observation_never_returns_declared_duration()
    {
        var cancelled = new CancellationToken(canceled: true);
        Assert.Equal(cancelled, Assert.Throws<OperationCanceledException>(() =>
            GeneratedMusicFlac.Inspect(RealMono(), cancelled)).CancellationToken);
    }

    [Fact]
    public void Both_desktop_entry_points_persist_before_display_and_label_the_duration_as_metadata()
    {
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.Music.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string create = File.ReadAllText(Path.Combine(root.FullName, relative));
        string chat = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        int music = chat.IndexOf("else if (route == RouteKind.Music)", StringComparison.Ordinal);
        Assert.True(music >= 0);
        string turn = chat[music..chat.IndexOf("else if (route == RouteKind.PrintableModel)", music, StringComparison.Ordinal)];
        int createSave = create.IndexOf("await MusicClient.SaveAsync(", StringComparison.Ordinal);
        int createView = create.IndexOf("ShowResult(path);", StringComparison.Ordinal);
        int chatSave = turn.IndexOf("await MusicClient.SaveAsync(", StringComparison.Ordinal);
        int chatAttach = turn.IndexOf("ChatMediaJobReconciler.ApplyCompleted(", StringComparison.Ordinal);
        Assert.True(createSave >= 0 && createView > createSave);
        Assert.True(chatSave >= 0 && chatAttach > chatSave);
        Assert.Contains("FLAC metadata reports", create);
        Assert.Contains("FLAC metadata: ≈", turn);
        string core = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.Server/MusicService.cs"));
        Assert.Contains("DurationSeconds = flac.DeclaredDurationSeconds", core);
        string save = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MusicClient.cs"));
        int worker = save.IndexOf("await Task.Run(", StringComparison.Ordinal);
        int decode = save.IndexOf("Convert.FromBase64String(encoded)", StringComparison.Ordinal);
        int admission = save.IndexOf("GeneratedMusicFlac.Inspect(decoded, ct)", StringComparison.Ordinal);
        int disk = save.IndexOf("FileMode.CreateNew", StringComparison.Ordinal);
        Assert.True(worker >= 0 && worker < decode && decode < admission && admission < disk);
        Assert.Contains("File.Move(staging, path, overwrite: false);", save);
        Assert.Contains("File.Delete(staging);", save);
    }
}
