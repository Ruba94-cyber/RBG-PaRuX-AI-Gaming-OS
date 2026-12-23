using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OnnxRuntimeTelemetryGuardTests
{
    [Fact]
    public async Task Opt_out_is_lazy_and_shared_before_all_callers_can_open_a_session()
    {
        int calls = 0;
        var guard = new OnnxRuntimeTelemetryGuard(() => Interlocked.Increment(ref calls));
        Assert.Equal(0, calls);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            guard.EnsureDisabled(CancellationToken.None);
            Assert.Equal(1, Volatile.Read(ref calls));
        })));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Failed_opt_out_blocks_all_load_attempts_without_retry_or_session_creation()
    {
        int failures = 0, sessions = 0;
        var guard = new OnnxRuntimeTelemetryGuard(() =>
        {
            failures++;
            throw new InvalidOperationException("Synthetic opt-out failure.");
        });
        void Attempt()
        {
            guard.EnsureDisabled(CancellationToken.None);
            sessions++;
        }
        Assert.Throws<InvalidOperationException>(Attempt);
        Assert.Throws<InvalidOperationException>(Attempt);
        Assert.Equal(1, failures);
        Assert.Equal(0, sessions);
    }

    [Fact]
    public void Cancellation_before_the_first_attempt_does_not_initialize_the_gate()
    {
        int calls = 0;
        var guard = new OnnxRuntimeTelemetryGuard(() => calls++);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => guard.EnsureDisabled(stopped.Token));
        Assert.Equal(0, calls);
        guard.EnsureDisabled(CancellationToken.None);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Cancellation_during_opt_out_stops_the_request_but_keeps_the_successful_opt_out()
    {
        using var stopped = new CancellationTokenSource();
        int calls = 0;
        var guard = new OnnxRuntimeTelemetryGuard(() =>
        {
            calls++;
            stopped.Cancel();
        });
        Assert.Throws<OperationCanceledException>(() => guard.EnsureDisabled(stopped.Token));
        guard.EnsureDisabled(CancellationToken.None);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Every_Core_retrieval_loader_checks_privacy_before_ORT_and_keeps_its_failure_boundary()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string folder = Path.Combine(root.FullName, "src", "PaRuX.Server");
        foreach (string loader in new[]
        {
            "EmbeddingService.cs", "RerankerService.cs",
            "Knowledge/MultilingualE5EmbeddingProvider.cs", "Knowledge/MultilingualRerankerProvider.cs"
        })
        {
            string source = File.ReadAllText(Path.Combine(folder, loader));
            int nativeStart = source.IndexOf("NativeEngine OpenNative(", StringComparison.Ordinal);
            // The cold loader takes an optional request token, so match the name and not one parameter list.
            int coldStart = source.IndexOf("private bool TryEnsureLoaded(", nativeStart, StringComparison.Ordinal);
            Assert.True(nativeStart >= 0 && coldStart > nativeStart, loader);
            string native = source[nativeStart..coldStart];
            int privacy = native.IndexOf("OnnxRuntimeTelemetryGuard.Process.EnsureDisabled(cancellationToken);",
                StringComparison.Ordinal);
            int options = native.IndexOf("new Microsoft.ML.OnnxRuntime.SessionOptions", StringComparison.Ordinal);
            int session = native.IndexOf("new InferenceSession", StringComparison.Ordinal);
            Assert.True(privacy >= 0 && session > privacy && (options < 0 || options > privacy), loader);
            Assert.Contains("try { return OpenNative(candidateFolder, token); }", source);
            Assert.Contains("catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)", source);
            string coldLoad = source[coldStart..];
            Assert.Contains("candidate = OpenNative(directory, _shutdown.Token);", coldLoad);
            int fallback = coldLoad.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
            Assert.True(fallback > 0 && coldLoad[fallback..].Contains("return false;", StringComparison.Ordinal), loader);
        }
    }

    [Fact]
    public void Without_an_applicable_native_policy_the_gate_leaves_loading_unchanged()
    {
        var guard = new OnnxRuntimeTelemetryGuard(null);
        guard.EnsureDisabled(CancellationToken.None);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => guard.EnsureDisabled(stopped.Token));
    }
}
