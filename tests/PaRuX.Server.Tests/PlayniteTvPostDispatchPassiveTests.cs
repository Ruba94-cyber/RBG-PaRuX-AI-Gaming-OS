using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteTvPostDispatchPassiveTests
{
    [Fact]
    public void Post_dispatch_reconciles_only_two_running_core_reads_before_any_gate_update()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "MainWindow.PlayniteTvConnection.cs"));
        int start = view.IndexOf("            if (postDispatchCore is not null)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int ordinary = view.IndexOf("GamingDisplaySnapshotDto? first = await GamingCoreTopologyProvider.Provider.ReadAsync(ct);", start,
            StringComparison.Ordinal);
        Assert.True(ordinary > start);
        string passive = view[start..ordinary];
        Assert.Equal(2, passive.Split("ReadRunningDisplayTopologyAsync(ct)", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("GetDisplayTopologyAsync", passive);
        Assert.DoesNotContain("EnsureRunningAsync", passive);
        Assert.DoesNotContain("TryStartPlayniteConsoleAsync", passive);
        Assert.Equal(2, passive.Split("canLaunch: false", StringSplitOptions.None).Length - 1);
        Assert.True(passive.LastIndexOf("!OwnsProbe()", StringComparison.Ordinal)
            < passive.IndexOf("_tvConnectionGate.Observe", StringComparison.Ordinal));
        Assert.Contains("postDispatchCore is null || PaRuXServerController.TryReadReviewedCoreIdentity() == postDispatchCore", view);
        Assert.Contains("QueuePlayniteTvProbe(PlayniteTvProbeTrigger.ReadOnlyBaseline, postDispatchCore: dispatchCore);", view);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "GamingOrchestratorClient.cs"));
        int runningStart = client.IndexOf("internal async Task<GamingDisplaySnapshotDto?> ReadRunningDisplayTopologyAsync(", StringComparison.Ordinal);
        Assert.True(runningStart >= 0);
        int runningEnd = client.IndexOf("public Task<GamingCallResult<List<GamingDisplayModeOptionDto>>> GetDisplayModesAsync", runningStart, StringComparison.Ordinal);
        Assert.True(runningEnd > runningStart);
        string running = client[runningStart..runningEnd];
        Assert.Contains("TryGetAuthenticatedRunningAsync(readToken)", running);
        Assert.DoesNotContain("EnsureRunningAsync", running);
    }
}
