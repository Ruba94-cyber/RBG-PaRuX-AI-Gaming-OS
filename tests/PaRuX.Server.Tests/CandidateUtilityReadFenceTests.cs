using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateUtilityReadFenceTests
{
    [Fact]
    public async Task Obsolete_read_can_neither_publish_late_value_nor_start_followup()
    {
        using var original = new CancellationTokenSource();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ownsView = true;
        var first = CandidateUtilityReadFence.ReadAsync(ct =>
        {
            Assert.Equal(original.Token, ct);
            return pending.Task;
        }, original.Token, () => ownsView);
        ownsView = false;
        pending.SetResult("obsolete");
        Assert.Null(await first);
        Assert.Null(await CandidateUtilityReadFence.ReadAsync<string>(
            _ => throw new InvalidOperationException("Stale followup should not start."), original.Token, () => ownsView));
    }

    [Fact]
    public async Task Current_followup_uses_original_token_and_late_cancellation_suppresses_result()
    {
        using var original = new CancellationTokenSource();
        Assert.Equal("comparison", await CandidateUtilityReadFence.ReadAsync(ct =>
        {
            Assert.Equal(original.Token, ct);
            return Task.FromResult("comparison");
        }, original.Token, () => true));
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var followup = CandidateUtilityReadFence.ReadAsync(ct =>
        {
            Assert.Equal(original.Token, ct);
            return pending.Task;
        }, original.Token, () => true);
        original.Cancel();
        pending.SetResult("old scope");
        Assert.Null(await followup);
    }

    [Fact]
    public async Task Old_shortlist_read_cannot_publish_after_leaving_and_reopening_the_same_text_tab()
    {
        var visit = new CandidateMeasuredShortlistVisit();
        object original = visit.Capture();
        bool textVisible = true;
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> old = CandidateUtilityReadFence.ReadAsync(_ => pending.Task,
            CancellationToken.None, () => visit.Owns(original, textVisible));
        Assert.False(old.IsCompleted);

        textVisible = false;
        visit.Retire();
        textVisible = true; // Same tab, same model and same uncancelled outer refresh.
        object latest = visit.Capture();
        Assert.NotSame(original, latest);
        Assert.True(visit.Owns(latest, textVisible));
        pending.SetResult("old measured result");
        Assert.Null(await old);
        Assert.Equal("fresh no winner", await CandidateUtilityReadFence.ReadAsync(
            _ => Task.FromResult("fresh no winner"), CancellationToken.None,
            () => visit.Owns(latest, textVisible)));
    }

    [Fact]
    public async Task Hidden_or_retired_shortlist_controls_do_not_start_a_read()
    {
        var visit = new CandidateMeasuredShortlistVisit();
        object original = visit.Capture();
        static Task<string> Unexpected(CancellationToken _) => throw new InvalidOperationException("Stale read.");
        Assert.Null(await CandidateUtilityReadFence.ReadAsync(Unexpected, CancellationToken.None,
            () => visit.Owns(original, textVisible: false)));
        visit.Retire();
        Assert.Null(await CandidateUtilityReadFence.ReadAsync(Unexpected, CancellationToken.None,
            () => visit.Owns(original, textVisible: true)));
    }

    [Fact]
    public void Text_tab_retires_only_shortlist_displays_and_a_new_read_uses_the_current_visit()
    {
        string tabs = Source("ModelHubView.Tabs.cs");
        int leave = tabs.IndexOf("if (_activeTab == ModelHubTab.Text)", StringComparison.Ordinal);
        int retire = tabs.IndexOf("_measuredShortlistVisit.Retire();", StringComparison.Ordinal);
        int clear = tabs.IndexOf("ClearMeasuredShortlistDisplays();", StringComparison.Ordinal);
        int switchTab = tabs.IndexOf("_activeTab = tab;", StringComparison.Ordinal);
        int redraw = tabs.IndexOf("if (tabChanged && tab == ModelHubTab.Text) RenderCandidates();", StringComparison.Ordinal);
        Assert.True(leave >= 0 && leave < retire && retire < clear && clear < switchTab && switchTab < redraw);
        Assert.DoesNotContain("InvalidateCandidateUtilityComparisons();", tabs[leave..switchTab]);

        string view = Source("ModelHubView.cs");
        int clearing = view.IndexOf("private void ClearMeasuredShortlistDisplays()", StringComparison.Ordinal);
        int next = view.IndexOf("private string? ReadCurrentUtilityComparisonMessage", StringComparison.Ordinal);
        Assert.True(clearing >= 0 && next > clearing);
        string clearingBody = view[clearing..next];
        Assert.Contains("_candidateMeasuredShortlistScopes.Clear();", clearingBody);
        Assert.Contains("_candidateMeasuredShortlistMessages.Clear();", clearingBody);
        Assert.DoesNotContain("_candidatePromotable", clearingBody);
        Assert.DoesNotContain("_candidateUtilityResultMessages", clearingBody);
        // 4b600d9d7: every comparison, shortlist or not, is bound to the visit captured when it started.
        Assert.Contains("object reviewVisit = _measuredShortlistVisit.Capture();", view);
        Assert.Contains("object? shortlistVisit = shortlistMatchingKeys is not null ? reviewVisit : null;", view);
        Assert.Contains("_measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)", view);
        Assert.Contains("originalScope, SelectionIsCurrent", view);
        Assert.Contains("scope is not null && SelectionIsCurrent()", view);
        int read = view.IndexOf("originalScope, SelectionIsCurrent", StringComparison.Ordinal);
        int owner = view.IndexOf("if (!OwnsReviewCard()) return;", read, StringComparison.Ordinal);
        int peer = view.IndexOf("if (!PeerMatchesAfterRead()", owner, StringComparison.Ordinal);
        int save = view.IndexOf("_candidateMeasuredShortlistScopes[candidateKey]", peer, StringComparison.Ordinal);
        Assert.True(read >= 0 && read < owner && owner < peer && peer < save);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore", view);
        Assert.Contains("ShowCoreRefreshNeeded();", view[peer..save]);
        Assert.Contains("_candidateMeasuredShortlistMessages[candidateKey] =\n", view.Replace("\r\n", "\n"));
        Assert.Contains("if (ReadCurrentUtilityComparisonMessage(candidate.Key) is { } comparisonMessage)", view);
    }

    private static string Source(string name)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", name);
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }

}
