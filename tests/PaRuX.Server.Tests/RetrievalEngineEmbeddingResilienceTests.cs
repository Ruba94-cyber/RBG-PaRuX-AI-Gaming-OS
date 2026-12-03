using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Net.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Embedding llama-server stays reachable during indexing on a slow, busy PC. The server is a staged, loopback-only process (no
/// model, no GPU). Root cause reproduced here: a /health answer slower than the former 500 ms limit made the next batch
/// kill and restart a live server.
/// </summary>
public sealed class RetrievalEngineEmbeddingResilienceTests : IDisposable
{
    private const string NativePeerProofRequired =
        "Requires Windows connected-peer attestation for the launched retrieval process.";

    private readonly string _modelPath = Path.Combine(Path.GetTempPath(), "parux-embed-resilience-" + Guid.NewGuid().ToString("N") + ".gguf");
    private readonly List<LlamaRetrievalServer> _servers = new();
    private int _spawns;

    public void Dispose()
    {
        foreach (LlamaRetrievalServer server in _servers)
            try { server.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { File.Delete(_modelPath); } catch { }
    }

    private LlamaRetrievalServer NewServer(int healthMs)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "runtime-stub", LocalAiPaths.LlamaServerExecutable);
        Assert.True(File.Exists(executable), "The staged PaRuX.RuntimeStub must exist for the real child process test.");
        File.WriteAllBytes(_modelPath, new byte[] { 1 });
        var server = new LlamaRetrievalServer(_modelPath, LlamaRetrievalMode.Embedding, () => false, new GamingHardOffRegistry(),
            _ => Task.FromResult(false))
        {
            LaunchOverrideForTests = port =>
            {
                Interlocked.Increment(ref _spawns);
                var info = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = Path.GetDirectoryName(executable)!,
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                info.ArgumentList.Add("--embedding");
                info.ArgumentList.Add("--port");
                info.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--parux-test-embedding-health-delay-ms");
                info.ArgumentList.Add(healthMs.ToString(CultureInfo.InvariantCulture));
                return info;
            },
            RecoveryDelays = new[] { TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20) }
        };
        _servers.Add(server);
        return server;
    }

    [WindowsFact(NativePeerProofRequired)]
    public async Task SlowHealthAnswer_DoesNotKillOrRestartALiveServer()
    {
        // 900 ms is above the former 500 ms probe limit: the old code restarted the process on the second batch.
        LlamaRetrievalServer server = NewServer(healthMs: 900);
        var provider = new LlamaCppEmbeddingProvider(server, "test-embed", "r1", dimensions: 2);
        await provider.EmbedBatchAsync(new[] { "one" }, CancellationToken.None);
        await provider.EmbedBatchAsync(new[] { "two" }, CancellationToken.None);
        await provider.EmbedBatchAsync(new[] { "three" }, CancellationToken.None);
        Assert.Equal(1, _spawns);
        Assert.Equal(0, server.ActiveLeases);
    }

    [WindowsFact(NativePeerProofRequired)]
    public async Task TransientConnectionFailures_AreRetriedThenSucceed()
    {
        LlamaRetrievalServer server = NewServer(healthMs: 0);
        int attempts = 0;
        string result = await server.RunResilientAsync(CancellationToken.None, (http, ct) =>
        {
            if (++attempts < 3) throw new HttpRequestException("No connection could be made because the target machine actively refused it.");
            return Task.FromResult("ok");
        });
        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
    }

    [WindowsFact(NativePeerProofRequired)]
    public async Task PersistentFailure_BecomesAFriendlyBilingualError_NotARawConnectionError()
    {
        LlamaRetrievalServer server = NewServer(healthMs: 0);
        int attempts = 0;
        var ex = await Assert.ThrowsAsync<RetrievalEngineUnavailableException>(() =>
            server.RunResilientAsync<string>(CancellationToken.None, (http, ct) =>
            {
                attempts++;
                throw new HttpRequestException("actively refused");
            }));
        Assert.Equal(4, attempts); // first try plus three bounded recoveries
        Assert.Contains("did not answer in time", ex.Message);
        Assert.Contains("non ha risposto in tempo", ex.Message);
        Assert.DoesNotContain("refused", ex.Message);
    }

    [WindowsFact(NativePeerProofRequired)]
    public async Task CallerCancellation_IsNeverRetried()
    {
        LlamaRetrievalServer server = NewServer(healthMs: 0);
        using var cts = new CancellationTokenSource();
        int attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            server.RunResilientAsync<string>(cts.Token, (http, ct) =>
            {
                attempts++;
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult("x");
            }));
        Assert.Equal(1, attempts);
    }

    [WindowsFact(NativePeerProofRequired)]
    public async Task LeaseIsHeldDuringTheRequest_AndReleasedAfter()
    {
        LlamaRetrievalServer server = NewServer(healthMs: 0);
        int during = -1;
        await server.RunAsync(CancellationToken.None, (http, ct) => { during = server.ActiveLeases; return Task.FromResult(0); });
        Assert.Equal(1, during);
        Assert.Equal(0, server.ActiveLeases);
    }

    [Fact]
    public void RetryClassification_SeparatesTransientTransportFromPermanentInputFailures()
    {
        Assert.True(LlamaRetrievalServer.IsTransientEngineFailure(new HttpRequestException(), CancellationToken.None));
        Assert.True(LlamaRetrievalServer.IsTransientEngineFailure(new SocketException(), CancellationToken.None));
        Assert.True(LlamaRetrievalServer.IsTransientEngineFailure(new TimeoutException(), CancellationToken.None));
        Assert.True(LlamaRetrievalServer.IsTransientEngineFailure(new TaskCanceledException(), CancellationToken.None));
        Assert.True(LlamaRetrievalServer.IsTransientEngineFailure(
            new InvalidOperationException("The retrieval process exited."), CancellationToken.None));
        Assert.False(LlamaRetrievalServer.IsTransientEngineFailure(new ArgumentException(), CancellationToken.None));
        Assert.False(LlamaRetrievalServer.IsTransientEngineFailure(
            new UnavailableDuringGamingException("Gaming is active."), CancellationToken.None));
        Assert.False(LlamaRetrievalServer.IsTransientEngineFailure(
            new InvalidOperationException("An unrelated operation failed."), CancellationToken.None));
    }

    [Fact]
    public async Task RepeatedPreLaunchProbeFailure_ReleasesLeasesAndGivesFriendlyError()
    {
        int probes = 0;
        var server = NewPreLaunchProbeServer(ct =>
        {
            probes++;
            return Task.FromException<bool>(new IOException("fixture-only probe failure"));
        });

        var ex = await Assert.ThrowsAsync<RetrievalEngineUnavailableException>(() =>
            server.RunResilientAsync<string>(CancellationToken.None,
                (_, _) => throw new InvalidOperationException("The failing probe must not allow a runtime request.")));

        Assert.Equal(4, probes);
        Assert.Equal(0, server.ActiveLeases);
        Assert.Contains("did not answer in time", ex.Message);
        Assert.Contains("non ha risposto in tempo", ex.Message);
        Assert.DoesNotContain("fixture-only", ex.Message);
    }

    [Fact]
    public async Task CallerCancellationDuringPreLaunchProbe_ReleasesLeaseWithoutRetry()
    {
        using var cts = new CancellationTokenSource();
        int probes = 0;
        var server = NewPreLaunchProbeServer(ct =>
        {
            probes++;
            cts.Cancel();
            return Task.FromCanceled<bool>(ct);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            server.RunResilientAsync<string>(cts.Token,
                (_, _) => throw new InvalidOperationException("The cancelled probe must not allow a runtime request.")));

        Assert.Equal(1, probes);
        Assert.Equal(0, server.ActiveLeases);
    }

    private LlamaRetrievalServer NewPreLaunchProbeServer(Func<CancellationToken, Task<bool>> probe)
    {
        File.WriteAllBytes(_modelPath, new byte[] { 1 });
        var server = new LlamaRetrievalServer(_modelPath, LlamaRetrievalMode.Embedding, () => false,
            new GamingHardOffRegistry(), probe)
        {
            RecoveryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero }
        };
        _servers.Add(server);
        return server;
    }

    [Fact]
    public void RetryClassification_CallerCancellationOverridesTransientTransport()
    {
        var cancelled = new CancellationToken(canceled: true);
        Assert.False(LlamaRetrievalServer.IsTransientEngineFailure(new HttpRequestException(), cancelled));
        Assert.False(LlamaRetrievalServer.IsTransientEngineFailure(new OperationCanceledException(cancelled), cancelled));
    }

    [Fact]
    public async Task IndexingBatch_WhenEngineStaysUnreachable_KeepsGoingWithAFriendlyNotice()
    {
        var identity = new RetrievalEmbeddingIdentity("p", "m", "r", 2, "retrieval");
        var provider = new ResolvedRetrievalEmbeddingProvider(identity, 0f, IsAvailable: true, BaselineFallback: false,
            (texts, ct) => throw new RetrievalEngineUnavailableException(new HttpRequestException("refused")));
        var notices = new List<string>();
        IReadOnlyList<float[]?> vectors = await RagStore.EmbedResolvedBatchAsync(
            provider, new[] { "a", "b" }, CancellationToken.None, notices.Add);
        // No vector is recorded, so the file is not marked complete and the next run resumes it; no raw error escapes.
        Assert.All(vectors, v => Assert.Null(v));
        Assert.Single(notices);
        Assert.Contains("PaRuX riprenderà", notices[0]);
        Assert.Contains("continue from where it stopped", notices[0]);
    }
}
