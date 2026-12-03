using System.Diagnostics;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>M4: a failure between StartOwned and the first health check must not leak a running llama-server.</summary>
public sealed class RetrievalStartFailureCleanupTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "parux-retr-leak-" + Guid.NewGuid().ToString("N"));

    public RetrievalStartFailureCleanupTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    [Fact]
    public async Task An_exception_after_the_child_started_stops_the_child()
    {
        string model = Path.Combine(_work, "m.gguf");
        File.WriteAllBytes(model, new byte[] { 1 });
        string staged = Path.Combine(AppContext.BaseDirectory, "runtime-stub");
        string executable = Path.Combine(staged, LocalAiPaths.LlamaServerExecutable);
        Assert.True(File.Exists(executable), "The managed runtime fixture's apphost must be staged.");
        Assert.True(File.Exists(Path.Combine(staged, "llama-server.runtimeconfig.json")));
        var registry = new GamingHardOffRegistry();
        await using var server = new LlamaRetrievalServer(
            model, LlamaRetrievalMode.Embedding, () => false, registry, _ => Task.FromResult(false))
        {
            // With no serving arguments this is an inert child. Not redirecting stdout
            // deliberately throws only after the actual owned OS process starts.
            LaunchOverrideForTests = _ => new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            }
        };

        // Check before DisposeAsync, so final teardown cannot mask a startup leak.
        var field = typeof(LlamaRetrievalServer).GetField("_scope",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        var scope = Assert.IsType<GamingChildScope>(field.GetValue(server));
        Assert.Equal(0, scope.TrackedCount);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.EnsureReadyAsync(timeout.Token));
        Assert.Contains("get_StandardOutput", error.StackTrace, StringComparison.Ordinal);
        // A stopped process is untracked only after the owned child is observed to exit.
        Assert.Equal(0, scope.TrackedCount);
        Assert.Throws<InvalidOperationException>(() => { _ = server.BaseUrl; });
    }
}
