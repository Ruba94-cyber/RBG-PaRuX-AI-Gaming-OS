using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteTvInitialBaselineFallbackWiringTests
{
    [Fact]
    public void Only_initial_enumeration_arms_the_single_passive_retry_for_the_live_probe()
    {
        string view = Read("MainWindow.PlayniteTvConnection.cs");
        Assert.Contains("if (!OwnsTvWatcher(sender) || _tvInitialEnumerationCompleted) return;", view);
        Assert.Contains("QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline, retryUnavailableInitialBaseline: true);", view);
        Assert.Contains("if (!retryUnavailableInitialBaseline || allowLaunch) return;", view);
        int start = view.IndexOf("var recovered = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(observationCore, OwnsProbe, ct);", StringComparison.Ordinal);
        Assert.True(start > 0);
        string recovered = view[start..view.IndexOf("GamingDisplaySnapshotDto? latest", start, StringComparison.Ordinal)];
        Assert.Contains("if (!OwnsProbe()) return;", recovered);
        Assert.Contains("ct.ThrowIfCancellationRequested();", recovered);
        Assert.Contains("recovered, canLaunch: false);", recovered);
        Assert.DoesNotContain("TryStartPlayniteConsoleAsync", recovered);
    }

    [Fact]
    public void Attested_topology_reads_are_bounded_and_do_not_start_core()
    {
        string client = Read("Services/PlayniteClient.cs");
        int start = client.IndexOf("internal Task<GamingDisplaySnapshotDto?> ReadConnectedTvTopologyAsync(", StringComparison.Ordinal);
        int end = client.IndexOf("internal Task<PlayniteStatusDto?> ReadConnectedTvStatusAsync(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string read = client[start..end];
        Assert.Contains("SendReviewedStartupRequestAsync<GamingDisplaySnapshotDto>(peer, HttpMethod.Get", read);
        Assert.Contains("/api/v1/gaming/displays", read);
        Assert.Contains("128 * 1024, TimeSpan.FromSeconds(2)", read);
        Assert.DoesNotContain("EnsureRunningAsync", read);

        int transport = client.IndexOf("private static async Task<T?> SendReviewedStartupRequestAsync<T>", StringComparison.Ordinal);
        Assert.True(transport >= 0);
        string reviewed = client[transport..client.IndexOf("public Task<GamingCallResult<PlayniteLaunchResultDto>> SwitchReviewedAsync(", transport,
            StringComparison.Ordinal)];
        Assert.Contains("budget.CancelAfter(timeout)", reviewed);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", reviewed);
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead, budget.Token", reviewed);
        Assert.Contains("ReviewedAuditHttpBody.ReadAsync<T>(response, maximumBytes, budget.Token", reviewed);
        Assert.Contains("ct.ThrowIfCancellationRequested();", reviewed[reviewed.IndexOf("catch (Exception", StringComparison.Ordinal)..]);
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
