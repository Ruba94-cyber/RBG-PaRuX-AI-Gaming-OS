using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingRuntimeStatusDriftTests
{
    [Theory]
    [InlineData("manifest")]
    [InlineData("python")]
    [InlineData("venv")]
    public async Task Observed_replacement_refuses_readiness_and_requires_a_fresh_probe(string changed)
    {
        using var fixture = new FingerprintFiles();
        TrainingRuntimeStatus before = Evidence("first");
        TrainingRuntimeStatus after = Evidence("second");
        Assert.Same(before, await fixture.Read(_ => Task.FromResult(before)));

        int calls = 0;
        TrainingRuntimeStatus rejected = await fixture.Read(_ =>
        {
            calls++;
            File.AppendAllText(fixture.FileFor(changed), "-replaced");
            return Task.FromResult(before);
        }, forceProbe: true);

        Assert.True(rejected.Installed);
        Assert.False(rejected.Ready);
        Assert.Null(rejected.Probe);
        Assert.Null(rejected.Manifest);
        Assert.Empty(rejected.AvailableMethods);
        Assert.Contains("changed during verification", rejected.Detail);

        Assert.Same(after, await fixture.Read(_ =>
        {
            calls++;
            return Task.FromResult(after);
        }));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Stable_environment_keeps_verified_status_and_cache_behavior()
    {
        using var fixture = new FingerprintFiles();
        TrainingRuntimeStatus expected = Evidence("stable");
        int calls = 0;
        Task<TrainingRuntimeStatus> Probe(CancellationToken _)
        {
            calls++;
            return Task.FromResult(expected);
        }

        Assert.Same(expected, await fixture.Read(Probe));
        Assert.Same(expected, await fixture.Read(Probe));
        Assert.Equal(1, calls);
    }

    private static TrainingRuntimeStatus Evidence(string version) =>
        new(true, true, new TrainingRuntimeProbe { ImportsValid = true, Backend = "cuda" },
            new TrainingRuntimeManifest { UnslothVersion = version }, new[] { TrainingMethod.Sft }, "fixture");

    private sealed class FingerprintFiles : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "parux-training-probe-" + Guid.NewGuid().ToString("N"));
        private string Venv => Path.Combine(root, "venv");
        private string Python => Path.Combine(Venv, "Scripts", "python.exe");

        public FingerprintFiles()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Python)!);
            foreach (string name in new[] { "manifest", "python", "venv" })
                File.WriteAllText(FileFor(name), "inert");
        }

        public string FileFor(string name) => name switch
        {
            "manifest" => TrainingRuntimeCatalog.ManifestPath(root),
            "python" => Python,
            _ => Path.Combine(Venv, "pyvenv.cfg"),
        };

        public Task<TrainingRuntimeStatus> Read(
            Func<CancellationToken, Task<TrainingRuntimeStatus>> probe, bool forceProbe = false) =>
            TrainingRuntimeCatalog.GetStatusForFingerprintAsync(root,
                () => TrainingRuntimeCatalog.ComputeFilesystemFingerprint(root, Venv, Python),
                probe, CancellationToken.None, forceProbe);

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
