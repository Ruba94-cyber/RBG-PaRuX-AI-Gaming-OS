using System.Net;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultilingualMmarcoPackReplacementTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-mmarco-pack-");
    private readonly KnowledgeSettingsStore _settings;
    private readonly string _runtime;

    public MultilingualMmarcoPackReplacementTests()
    {
        _settings = new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json"));
        _settings.Save(new KnowledgeSettings { StrictOffline = false });
        _runtime = Path.Combine(_root.FullName, "rerank-mmarco");
    }

    [Fact]
    public async Task Strict_offline_refuses_before_creating_workspace_or_preparing_any_pack()
    {
        _settings.Save(new KnowledgeSettings { StrictOffline = true });
        int prepares = 0;
        using var service = new MultilingualRerankerProvider(_runtime)
        {
            SettingsOverrideForTests = _settings,
            PreparePackForTests = (_, _) =>
            {
                Interlocked.Increment(ref prepares);
                throw new InvalidOperationException("The dormant installer must not prepare anything.");
            }
        };
        await Assert.ThrowsAsync<OfflineBlockedException>(() => service.InstallAsync(null, default));
        Assert.Equal(0, prepares);
        Assert.False(Directory.Exists(_runtime));
        Assert.False(service.IsAvailable);
    }

    [Fact]
    public async Task Pin_mismatch_stays_private_and_preserves_flat_model_tokenizer_and_selection()
    {
        WriteFlatFixtures();
        byte[] modelBefore = File.ReadAllBytes(Path.Combine(_runtime, "model.onnx"));
        byte[] vocabBefore = File.ReadAllBytes(Path.Combine(_runtime, "tokenizer.json"));
        using var bad = new InertHandler();
        using var service = new MultilingualRerankerProvider(_runtime)
        {
            SettingsOverrideForTests = _settings,
            PreparePackForTests = (workspace, ct) => PinnedRetrievalPackStage.PrepareFixtureAsync(workspace,
                PinnedRetrievalPackStage.Engine.MultilingualMmarco, PinnedModelManifest.MultilingualRerankerInt8, bad, _settings, ct)
        };
        await Assert.ThrowsAsync<ModelIntegrityException>(() => service.InstallAsync(null, default));
        Assert.Equal(1, bad.Requests);
        Assert.Equal(modelBefore, File.ReadAllBytes(Path.Combine(_runtime, "model.onnx")));
        Assert.Equal(vocabBefore, File.ReadAllBytes(Path.Combine(_runtime, "tokenizer.json")));
        string workspace = Path.Combine(_runtime, ".parux-packs");
        Assert.Empty(Directory.GetDirectories(workspace));
        Assert.Empty(Directory.GetFiles(workspace, "*.active.json"));
        Assert.True(service.IsAvailable); // Original flat bundle only; no native load.
    }

    [Fact]
    public async Task Shutdown_cancels_preparing_install_and_refuses_new_scoring_or_install()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new MultilingualRerankerProvider(_runtime)
        {
            SettingsOverrideForTests = _settings,
            PreparePackForTests = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("Unreachable.");
            }
        };
        using var safety = new CancellationTokenSource(Limit);
        Task<string> pending = service.InstallAsync(null, safety.Token);
        await entered.Task.WaitAsync(safety.Token);
        service.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.All(service.TryScoreBatch("owned test question", ["first", "second"]), item => Assert.Null(item));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.InstallAsync(null, default));
        Assert.False(service.IsAvailable);
        Assert.Empty(Directory.GetFiles(Path.Combine(_runtime, ".parux-packs"), "*.active.json"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Version\":1,\"Revision\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"Active\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\",\"Previous\":null}")]
    public void Explicit_malformed_or_missing_generation_never_falls_back_to_flat_files(string pointer)
    {
        WriteFlatFixtures();
        using var service = new MultilingualRerankerProvider(_runtime);
        Assert.True(service.IsAvailable);
        string workspace = Directory.CreateDirectory(Path.Combine(_runtime, ".parux-packs")).FullName;
        Assert.True(LocalFileProtection.RestrictToCurrentUser(workspace));
        Assert.True(service.IsAvailable);
        File.WriteAllText(Path.Combine(workspace, ".parux-reranker-mmarco.active.json"), pointer);
        Assert.False(service.IsAvailable);
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(service.GetStatus()).GetProperty("loaded").GetBoolean());
        Assert.All(service.TryScoreBatch("synthetic query", ["first", "second"]), item => Assert.Null(item));
        Assert.True(File.Exists(Path.Combine(_runtime, "model.onnx")));
    }

    private void WriteFlatFixtures()
    {
        Directory.CreateDirectory(_runtime);
        File.WriteAllText(Path.Combine(_runtime, "model.onnx"), "inert flat model");
        File.WriteAllText(Path.Combine(_runtime, "tokenizer.json"), "inert flat tokenizer");
    }

    private sealed class InertHandler : HttpMessageHandler
    {
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("not the pinned candidate"u8.ToArray())
            });
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
