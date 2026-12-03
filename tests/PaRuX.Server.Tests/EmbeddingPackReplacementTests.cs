using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmbeddingPackReplacementTests
{
    [Fact]
    public async Task Drain_precedes_retirement_and_only_one_native_handle_is_represented_at_a_time()
    {
        var old = new Fixture();
        var staged = new Fixture();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fixture current = old;
        var replace = EmbeddingPackReplacement.RunAsync(drained.Task, TimeSpan.FromSeconds(5),
            () => old.Dispose(), () =>
            {
                Assert.True(old.Disposed);
                return staged;
            },
            candidate => { current = candidate; return Task.CompletedTask; }, candidate => candidate.Dispose(), default);
        Assert.False(old.Disposed);
        Assert.Same(old, current);
        Assert.False(replace.IsCompleted);
        drained.SetResult();
        await replace.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(staged, current);
        Assert.False(staged.Disposed);
    }

    [Fact]
    public async Task Unconfirmed_drain_or_cancellation_does_not_retire_or_probe()
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int touched = 0;
        Task Run(TimeSpan budget, CancellationToken token) => EmbeddingPackReplacement.RunAsync(blocked.Task,
            budget, () => touched++, () => { touched++; return new Fixture(); },
            _ => { touched++; return Task.CompletedTask; }, _ => touched++, token);
        await Assert.ThrowsAsync<TimeoutException>(() => Run(TimeSpan.Zero, default));
        using var stop = new CancellationTokenSource();
        Task pending = Run(TimeSpan.FromSeconds(5), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, touched);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Loss_of_commit_authority_discards_probe_and_leaves_prior_selection(bool cancelDuringProbe)
    {
        var native = new Fixture();
        using var stop = new CancellationTokenSource();
        int commitCalls = 0;
        Task result = EmbeddingPackReplacement.RunAsync(Task.CompletedTask, TimeSpan.FromSeconds(5), () => { },
            () => { if (cancelDuringProbe) stop.Cancel(); return native; },
            _ => { commitCalls++; throw new ObjectDisposedException("owner"); },
            failed => failed.Dispose(), stop.Token);
        if (cancelDuringProbe) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        else await Assert.ThrowsAsync<ObjectDisposedException>(() => result);

        Assert.Equal(cancelDuringProbe ? 0 : 1, commitCalls);
        Assert.True(native.Disposed);
    }

    [Fact]
    public async Task Strict_offline_service_preflight_does_not_call_pack_preparation()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-no-offline-embedding-install-");
        try
        {
            var settings = new KnowledgeSettingsStore(Path.Combine(temp.FullName, "settings.json"));
            settings.Save(new KnowledgeSettings { StrictOffline = true });
            string root = Path.Combine(temp.FullName, "embedding");
            int attempts = 0;
            using var service = new EmbeddingService(root)
            {
                SettingsOverrideForTests = settings,
                PreparePackForTests = (_, _) =>
                {
                    Interlocked.Increment(ref attempts);
                    throw new InvalidOperationException("Unexpected prepare attempt.");
                }
            };
            await Assert.ThrowsAsync<OfflineBlockedException>(() => service.InstallEngineAsync(null, default));
            Assert.Equal(0, attempts);
            Assert.False(Directory.Exists(root));
            Assert.False(service.IsInstalled);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Flat_bundle_presence_remains_when_no_pointer_but_malformed_pointer_does_not_fall_back()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-embedding-observe-");
        try
        {
            File.WriteAllText(Path.Combine(temp.FullName, "model.onnx"), "inert fixture");
            File.WriteAllText(Path.Combine(temp.FullName, "vocab.txt"), "inert fixture");
            using var service = new EmbeddingService(temp.FullName);
            Assert.True(service.IsInstalled); // Presence only, no native activation.
            var workspace = temp.CreateSubdirectory(".parux-packs");
            Assert.True(LocalFileProtection.RestrictToCurrentUser(workspace.FullName));
            Assert.True(service.IsInstalled);
            File.WriteAllText(Path.Combine(workspace.FullName, ".parux-embedding-minilm.active.json"), "{}");
            Assert.False(service.IsInstalled);
            Assert.True(File.Exists(Path.Combine(temp.FullName, "model.onnx")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task Installed_observation_is_structural_while_cold_resolution_still_checks_full_pin()
    {
        const PinnedRetrievalPackStage.Engine engine = PinnedRetrievalPackStage.Engine.MiniLmEmbedding;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-embedding-presence-proof-");
        try
        {
            var workspace = temp.CreateSubdirectory("pack");
            Assert.True(LocalFileProtection.RestrictToCurrentUser(workspace.FullName));
            var settings = new KnowledgeSettingsStore(Path.Combine(temp.FullName, "settings.json"));
            settings.Save(new KnowledgeSettings { StrictOffline = false });
            byte[] data = [1, 2, 3];
            var manifest = new PinnedModelManifest("synthetic/model", new string('c', 40),
                [new PinnedFile("model.onnx", "model.onnx", data.Length,
                    Sha256: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)))]);
            var store = RetrievalPackGenerationStore.ForFixture(workspace.FullName, engine, manifest);
            using var handler = new OnePinnedMember(data);
            using var stage = await PinnedRetrievalPackStage.PrepareFixtureAsync(workspace.FullName, engine, manifest,
                handler, settings, default);
            string id = await store.PublishAsync(stage, default);
            var prior = await store.ResolveAsync(default);
            var activated = await store.ActivateAsync(id, prior.Selection, default);
            Assert.NotNull(activated.GenerationDirectory);
            string model = Path.Combine(activated.GenerationDirectory, "model.onnx");
            File.WriteAllBytes(model, [3, 2, 1]);
            Assert.Equal(activated.GenerationDirectory, store.ObserveInstalledDirectory());
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ResolveAsync(default));
            File.Delete(model);
            Assert.Throws<InvalidDataException>(() => store.ObserveInstalledDirectory());
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class OnePinnedMember(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
    }

    private sealed class Fixture : IDisposable
    {
        internal bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
