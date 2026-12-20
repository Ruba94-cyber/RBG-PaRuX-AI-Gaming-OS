using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteTvProbeBindingTests
{
    [Theory]
    [InlineData("same", true)]
    [InlineData("subset", false)]
    [InlineData("different-tv", false)]
    [InlineData("watcher", false)]
    [InlineData("ticket", false)]
    [InlineData("armed-selection", false)]
    [InlineData("opt-out", false)]
    [InlineData("cancelled", false)]
    [InlineData("retired-incarnation-with-identical-key", false)]
    public async Task Selection_and_watcher_are_checked_again_after_waiting_for_status(string change, bool allowed)
    {
        object watcher = new(), replacement = new();
        using var ticket = new CancellationTokenSource();
        using var replacementTicket = new CancellationTokenSource();
        object active = watcher;
        CancellationTokenSource activeTicket = ticket;
        string? armed = "A|B", live = "A|B";
        object incarnation = new();
        var binding = new PlayniteTvProbeBinding(watcher, ticket, "A|B", incarnation);
        var status = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int dispatched = 0;
        var check = FinishAsync();
        switch (change)
        {
            case "subset": live = "A"; break; // The requested TV A is still selected.
            case "different-tv": live = "A|C"; break;
            case "watcher": active = replacement; break;
            case "ticket": activeTicket = replacementTicket; break;
            case "armed-selection": armed = "A"; break;
            case "opt-out": live = null; break;
            case "cancelled": ticket.Cancel(); break;
            case "retired-incarnation-with-identical-key": incarnation = new(); break;
        }
        status.SetResult();
        await check;
        Assert.Equal(allowed ? 1 : 0, dispatched);

        async Task FinishAsync()
        {
            if (!binding.IsCurrent(active, activeTicket, armed, live, incarnation)) return;
            await status.Task;
            if (binding.IsCurrent(active, activeTicket, armed, live, incarnation)) dispatched++;
        }
    }

    [Fact]
    public void The_automatic_await_revalidates_ownership_without_falling_back_to_an_ordinary_launch()
    {
        string Read(string name)
        {
            string relative = Path.Combine("src", "PaRuX.App", name);
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, relative));
        }

        string probe = Read("MainWindow.PlayniteTvConnection.cs");
        Assert.Contains("new PlayniteTvProbeBinding(watcher, ticket, selection, incarnation)", probe);
        Assert.Contains("_tvConnectionSelectionKey, EligibleTvConnectionSelectionKey(), SettingsStore.Current.CommittedTvConnection)", probe);
        Assert.Contains("ownsAutomaticTv: OwnsProbe", probe);

        string startup = Read("MainWindow.PlayniteStartup.cs");
        int procedure = startup.IndexOf("Task<ConsolePlayniteStartResult> TryStartPlayniteConsoleAsync", StringComparison.Ordinal);
        Assert.True(procedure >= 0);
        string handoff = startup[procedure..];
        const string fence = "if (automaticTv != null && !CanDispatchAutomaticTv())";
        int before = handoff.IndexOf(fence, StringComparison.Ordinal);
        int status = handoff.IndexOf("await PlayniteClient.Current.GetStatusAsync", StringComparison.Ordinal);
        int after = handoff.LastIndexOf(fence, StringComparison.Ordinal);
        int launch = handoff.IndexOf("await PlayniteClient.Current.LaunchForConnectedTvAsync", StringComparison.Ordinal);
        Assert.True(before >= 0 && before < status && status < after && after < launch);
        Assert.Contains("ownsAutomaticTv?.Invoke() == true", handoff[..before]);
        Assert.Contains("result = automaticTv == null", handoff[after..launch]);
    }
    [Fact]
    public void The_automatic_start_acknowledgement_is_fenced_before_any_shell_handoff()
    {
        const string relative = "src/PaRuX.App/MainWindow.PlayniteStartup.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int launch = source.IndexOf("await PlayniteClient.Current.LaunchForConnectedTvAsync", StringComparison.Ordinal);
        Assert.True(launch >= 0);
        string followUp = source[launch..];
        int acknowledgement = followUp.IndexOf("if (automaticTv != null && (!result.Succeeded", StringComparison.Ordinal);
        int lease = followUp.IndexOf("|| !CanDispatchAutomaticTv()))", StringComparison.Ordinal);
        int refusal = followUp.IndexOf("return ConsolePlayniteStartResult.Unavailable;", StringComparison.Ordinal);
        int handoff = followUp.IndexOf("_playniteConsoleHandoffActive = true;", StringComparison.Ordinal);
        int read = followUp.IndexOf(".ReadRunningDisplayTopologyAsync(cancellationToken)", StringComparison.Ordinal);
        int recheck = followUp.IndexOf("if (!CanDispatchAutomaticTv() || !PlayniteTvConnectionGate.Matches(currentTopology, automaticTv))",
            StringComparison.Ordinal);
        Assert.True(acknowledgement >= 0 && acknowledgement < lease && lease < refusal
            && refusal < read && read < recheck && recheck < handoff);
        Assert.Contains("if (automaticTv != null)", followUp[refusal..read]);
        string guard = followUp[acknowledgement..refusal];
        Assert.Contains("Outcome: \"started\", Mode: PlayniteModes.Console", guard);
    }

}
