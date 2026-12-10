using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ThreedExportPublicationTests
{
    private static readonly byte[] Previous = [0xA1, 0xB2];
    private static readonly byte[] Next = [0x11, 0x22, 0x33];

    [Theory]
    [InlineData("obj")]
    [InlineData("stl")]
    [InlineData("usdz")]
    public async Task Replaces_an_explicit_export_only_after_the_complete_stage(string format)
    {
        using var root = new Fixture();
        string output = Path.Combine(root.DirectoryName, "export." + format);
        File.WriteAllBytes(output, Previous);
        await ThreedExportService.PublishExportAsync(output, root.DirectoryName, Next, default, () =>
        {
            Assert.Equal(Previous, File.ReadAllBytes(output));
            Assert.Equal(Next, File.ReadAllBytes(Assert.Single(Directory.GetFiles(root.DirectoryName, "*.partial"))));
        });
        Assert.Equal(Next, File.ReadAllBytes(output));
        Assert.Equal(new[] { output }, Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task Cancellation_or_failure_before_replacement_preserves_every_previous_byte()
    {
        using var root = new Fixture();
        string output = Path.Combine(root.DirectoryName, "export.obj");
        File.WriteAllBytes(output, Previous);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ThreedExportService.PublishExportAsync(output, root.DirectoryName, Next, cancellation.Token, cancellation.Cancel));
        Assert.Equal(Previous, File.ReadAllBytes(output));
        await Assert.ThrowsAsync<IOException>(() =>
            ThreedExportService.PublishExportAsync(output, root.DirectoryName, Next, default,
                () => throw new IOException("Synthetic prepublication failure.")));
        Assert.Equal(Previous, File.ReadAllBytes(output));
        Assert.Equal(new[] { output }, Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task Refuses_paths_outside_the_root_before_creating_staging()
    {
        using var root = new Fixture();
        using var other = new Fixture();
        string foreign = Path.Combine(other.DirectoryName, "outside.stl");
        File.WriteAllBytes(foreign, Previous);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ThreedExportService.PublishExportAsync(foreign, root.DirectoryName, Next, default));
        Assert.Equal(Previous, File.ReadAllBytes(foreign));
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task A_new_symbolic_link_is_refused_when_the_final_path_is_rechecked()
    {
        if (OperatingSystem.IsWindows()) return; // Windows link/reparse acceptance needs native privileges.
        using var root = new Fixture();
        using var other = new Fixture();
        string output = Path.Combine(root.DirectoryName, "export.usdz");
        string foreign = Path.Combine(other.DirectoryName, "other.usdz");
        File.WriteAllBytes(foreign, Previous);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ThreedExportService.PublishExportAsync(output, root.DirectoryName, Next, default,
                () => File.CreateSymbolicLink(output, foreign)));
        Assert.Equal(Previous, File.ReadAllBytes(foreign));
        Assert.Equal(new[] { output }, Directory.GetFiles(root.DirectoryName));
    }

    private sealed class Fixture : IDisposable
    {
        internal string DirectoryName { get; } = Directory.CreateTempSubdirectory("parux-glb-export-fixture-").FullName;
        public void Dispose() => Directory.Delete(DirectoryName, recursive: true);
    }
}
