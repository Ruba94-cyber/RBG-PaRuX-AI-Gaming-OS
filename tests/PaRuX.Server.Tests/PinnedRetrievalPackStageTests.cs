using System.Net;
using System.Security.Cryptography;
using PaRuX.Server.Knowledge;
using Xunit;
using Stage = PaRuX.Server.Knowledge.PinnedRetrievalPackStage;

namespace PaRuX.Server.Tests;

public sealed class PinnedRetrievalPackStageTests : IDisposable
{
    private static readonly byte[] Model = "inert model fixture"u8.ToArray();
    private static readonly byte[] Vocab = "inert tokenizer fixture"u8.ToArray();
    private static readonly byte[] Existing = "previous serving bytes"u8.ToArray();
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-pinned-pack-");
    private readonly string _workspace;
    private readonly string _serving;
    private readonly KnowledgeSettingsStore _settings;

    public PinnedRetrievalPackStageTests()
    {
        _workspace = _root.CreateSubdirectory("pack-workspace").FullName;
        Assert.True(LocalFileProtection.RestrictToCurrentUser(_workspace));
        _serving = _root.CreateSubdirectory("serving").FullName;
        File.WriteAllBytes(Path.Combine(_serving, "model.onnx"), Existing);
        File.WriteAllBytes(Path.Combine(_serving, "vocab.txt"), Existing);
        _settings = new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json"));
        SetOffline(false);
    }

    [Fact]
    public async Task Simultaneous_install_refuses_before_second_download_and_receipt_holds_exact_stage()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var holder = new Handler(async (name, ct) =>
        {
            if (name == "model.onnx")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return Bytes(name);
        });
        using var competitor = new Handler((name, _) => Task.FromResult(Bytes(name)));
        using var guard = new CancellationTokenSource(Limit);
        Task<Stage> first = Prepare(holder, guard.Token);
        Stage receipt;
        try
        {
            await entered.Task.WaitAsync(guard.Token);
            await Assert.ThrowsAsync<Stage.BusyException>(() => Prepare(competitor, guard.Token));
            Assert.Equal(0, competitor.Requests);
            AssertServingUnchanged();
            release.TrySetResult();
            receipt = await first.WaitAsync(guard.Token);
        }
        finally { release.TrySetResult(); }

        string stage = receipt.DirectoryPath;
        using (receipt)
        {
            Assert.Equal(2, holder.Requests);
            Assert.Equal(Model, File.ReadAllBytes(Path.Combine(stage, "model.onnx")));
            Assert.Equal(Vocab, File.ReadAllBytes(Path.Combine(stage, "vocab.txt")));
            Assert.Equal(2, Directory.GetFileSystemEntries(stage).Length);
            await Assert.ThrowsAsync<Stage.BusyException>(() => Prepare(competitor, guard.Token));
            Assert.Equal(0, competitor.Requests);
        }
        Assert.False(Directory.Exists(stage));
        using var retry = await Prepare(competitor, guard.Token);
        Assert.NotEqual(stage, retry.DirectoryPath);
        AssertServingUnchanged();
    }

    [Fact]
    public async Task Cancelling_second_member_cleans_only_owned_stage_and_retry_can_prepare()
    {
        using var stop = new CancellationTokenSource(Limit);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var paused = new Handler(async (name, ct) =>
        {
            if (name == "vocab.txt")
            {
                second.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return Bytes(name);
        });
        Task<Stage> pending = Prepare(paused, stop.Token);
        await second.Task.WaitAsync(stop.Token);
        string directory = Assert.Single(Directory.GetDirectories(_workspace));
        Assert.Equal(Model, File.ReadAllBytes(Path.Combine(directory, "model.onnx")));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(Directory.GetDirectories(_workspace));
        AssertServingUnchanged();

        using var retryHandler = new Handler((name, _) => Task.FromResult(Bytes(name)));
        using var retry = await Prepare(retryHandler, default);
        Assert.True(Directory.Exists(retry.DirectoryPath));
        AssertServingUnchanged();
    }

    [Fact]
    public async Task Wrong_second_digest_refuses_entire_stage_without_serving_writes()
    {
        using var bad = new Handler((name, _) =>
            Task.FromResult(name == "vocab.txt" ? new byte[Vocab.Length] : Model));
        await Assert.ThrowsAsync<ModelIntegrityException>(() => Prepare(bad, default));
        Assert.Equal(2, bad.Requests);
        Assert.Empty(Directory.GetDirectories(_workspace));
        AssertServingUnchanged();
    }

    [Fact]
    public async Task Offline_refuses_before_stage_or_request_and_is_rechecked_between_members()
    {
        SetOffline(true);
        using (var blocked = new Handler((name, _) => Task.FromResult(Bytes(name))))
        {
            await Assert.ThrowsAsync<OfflineBlockedException>(() => Prepare(blocked, default));
            Assert.Equal(0, blocked.Requests);
            Assert.Empty(Directory.GetFileSystemEntries(_workspace));
        }

        SetOffline(false);
        using var flipsOffline = new Handler((name, _) =>
        {
            if (name == "model.onnx") SetOffline(true);
            return Task.FromResult(Bytes(name));
        });
        await Assert.ThrowsAsync<OfflineBlockedException>(() => Prepare(flipsOffline, default));
        Assert.Equal(1, flipsOffline.Requests);
        Assert.Empty(Directory.GetDirectories(_workspace));
        AssertServingUnchanged();
    }

    private Task<Stage> Prepare(Handler handler, CancellationToken ct) =>
        Stage.PrepareFixtureAsync(_workspace, Stage.Engine.MiniLmEmbedding,
            new PinnedModelManifest("synthetic/model", new string('a', 40),
                [Pinned("model.onnx", Model), Pinned("vocab.txt", Vocab)]), handler, _settings, ct);

    private static PinnedFile Pinned(string name, byte[] payload) =>
        new(name, name, payload.Length, Sha256: Convert.ToHexString(SHA256.HashData(payload)));

    private static byte[] Bytes(string name) => name switch
    {
        "model.onnx" => Model,
        "vocab.txt" => Vocab,
        _ => throw new InvalidOperationException("Unexpected file in test manifest.")
    };

    private void SetOffline(bool value) => _settings.Save(new KnowledgeSettings { StrictOffline = value });

    private void AssertServingUnchanged()
    {
        Assert.Equal(Existing, File.ReadAllBytes(Path.Combine(_serving, "model.onnx")));
        Assert.Equal(Existing, File.ReadAllBytes(Path.Combine(_serving, "vocab.txt")));
    }

    private sealed class Handler(Func<string, CancellationToken, Task<byte[]>> read) : HttpMessageHandler
    {
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var bytes = await read(Path.GetFileName(request.RequestUri!.AbsolutePath), ct);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
