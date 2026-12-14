using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteTvInitialBaselineFallbackWiringTests
{
    [Fact]
    public void Only_initial_enumeration_arms_the_single_passive_retry_for_the_live_probe()
    {
        string view = Read("MainWindow.PlayniteTvConnection.cs");
        Assert.Contains("if (_tvConnectionWatcher != sender || _tvInitialEnumerationCompleted) return;", view);
        Assert.Contains("QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline, retryUnavailableInitialBaseline: true);", view);
        Assert.Contains("if (!retryUnavailableInitialBaseline || allowLaunch) return;", view);
        int start = view.IndexOf("var recovered = await GamingOrchestratorClient.Current.ReadRunningDisplayTopologyAsync(ct);", StringComparison.Ordinal);
        Assert.True(start > 0);
        string recovered = view[start..view.IndexOf("GamingDisplaySnapshotDto? latest", start, StringComparison.Ordinal)];
        Assert.Contains("if (!OwnsProbe()) return;", recovered);
        Assert.Contains("ct.ThrowIfCancellationRequested();", recovered);
        Assert.Contains("recovered, canLaunch: false);", recovered);
        Assert.DoesNotContain("TryStartPlayniteConsoleAsync", recovered);
    }

    [Fact]
    public void Additional_read_stays_on_the_existing_authenticated_running_Core_read_route()
    {
        string client = Read("Services/GamingOrchestratorClient.cs");
        int start = client.IndexOf("internal async Task<GamingDisplaySnapshotDto?> ReadRunningDisplayTopologyAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string read = client[start..client.IndexOf("public Task<GamingCallResult<List<GamingDisplayModeOptionDto>>> GetDisplayModesAsync", start, StringComparison.Ordinal)];
        Assert.Contains("TryGetAuthenticatedRunningAsync(", read);
        Assert.Contains("if (bootstrap is null) return null;", read);
        Assert.Contains("HttpMethod.Get", read);
        Assert.Contains("/api/v1/gaming/displays", read);
        Assert.DoesNotContain("EnsureRunningAsync", read);
    }

    [Fact]
    public void The_running_Core_attempt_bounds_headers_body_and_parse_without_settling_watcher_cancellation()
    {
        string client = Read("Services/GamingOrchestratorClient.cs");
        int start = client.IndexOf("internal async Task<GamingDisplaySnapshotDto?> ReadRunningDisplayTopologyAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string read = client[start..client.IndexOf("public Task<GamingCallResult<List<GamingDisplayModeOptionDto>>> GetDisplayModesAsync", start, StringComparison.Ordinal)];
        Assert.Contains("new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider ?? TimeProvider.System)", read);
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token)", read);
        Assert.Contains("TryGetAuthenticatedRunningAsync(readToken)", read);
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead, readToken", read);
        Assert.Contains("LoadIntoBufferAsync(128 * 1024, readToken)", read);
        Assert.Contains("ReadAsync<GamingDisplaySnapshotDto>(response, JsonOptions, readToken)", read);
        Assert.Contains("catch (OperationCanceledException) when (timeout.IsCancellationRequested)", read);
        Assert.Contains("ct.ThrowIfCancellationRequested();", read[read.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal)..]);
    }

    private static string Read(string relative)
    {
        string path = Path.Combine("src", "PaRuX.App", relative);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
