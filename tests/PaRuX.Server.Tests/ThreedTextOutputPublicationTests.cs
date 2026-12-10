using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ThreedTextOutputPublicationTests
{
    private static readonly byte[] Synthetic = [0x67, 0x6C, 0x54, 0x46, 1, 2, 3];

    [Fact]
    public async Task Publishes_only_after_closing_the_complete_staging_file()
    {
        using var root = new Fixture();
        int checks = 0;
        await ThreedTextTo3dPipeline.PublishGeneratedGlbAsync(root.Destination, Synthetic, () =>
        {
            checks++;
            Assert.False(File.Exists(root.Destination));
            if (checks == 2)
                Assert.Equal(Synthetic, File.ReadAllBytes(Assert.Single(Directory.GetFiles(root.DirectoryName, "*.partial"))));
        }, default);

        Assert.Equal(2, checks);
        Assert.Equal(Synthetic, File.ReadAllBytes(root.Destination));
        Assert.Equal(new[] { root.Destination }, Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task No_replace_preserves_a_destination_created_after_staging()
    {
        using var root = new Fixture();
        byte[] other = [0xAF, 0x10];
        int checks = 0;
        await Assert.ThrowsAnyAsync<IOException>(() =>
            ThreedTextTo3dPipeline.PublishGeneratedGlbAsync(root.Destination, Synthetic, () =>
            {
                if (++checks == 2) File.WriteAllBytes(root.Destination, other);
            }, default));

        Assert.Equal(other, File.ReadAllBytes(root.Destination));
        Assert.Equal(new[] { root.Destination }, Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task Cancellation_before_the_move_discards_only_staging()
    {
        using var root = new Fixture();
        using var cancellation = new CancellationTokenSource();
        int checks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ThreedTextTo3dPipeline.PublishGeneratedGlbAsync(root.Destination, Synthetic, () =>
            {
                if (++checks == 2) cancellation.Cancel();
            }, cancellation.Token));

        Assert.Equal(2, checks);
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task Gaming_entered_while_model_result_arrives_refuses_publication_and_completion()
    {
        using var root = new Fixture();
        bool gaming = false;
        int progress = 0;
        var pipeline = new ThreedTextTo3dPipeline(
            _ => Task.FromResult(new ThreedEngineStatus { Installed = true, DepthCacheDetected = true }),
            (_, _) => Task.FromResult(new MediaAsset { Base64Data = "AQ==" }),
            (_, _) =>
            {
                gaming = true;
                return Task.FromResult(new ThreedGenerateResponse { Base64Data = Convert.ToBase64String(Synthetic) });
            },
            () => gaming, root.DirectoryName);

        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() => pipeline.GenerateAsync(
            new ThreedTextTo3dRequest { Prompt = "Synthetic only" },
            new InlineProgress(item => progress = item.Percent), default));
        Assert.Equal(60, progress);
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
    }

    private sealed class InlineProgress(Action<ThreedPipelineProgress> report) : IProgress<ThreedPipelineProgress>
    {
        public void Report(ThreedPipelineProgress value) => report(value);
    }

    private sealed class Fixture : IDisposable
    {
        internal string DirectoryName { get; } = Directory.CreateTempSubdirectory("parux-glb-staged-fixture-").FullName;
        internal string Destination => Path.Combine(DirectoryName, "synthetic.glb");
        public void Dispose() => Directory.Delete(DirectoryName, recursive: true);
    }
}
