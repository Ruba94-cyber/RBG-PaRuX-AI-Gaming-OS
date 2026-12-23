using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherOpenReviewWiringTests
{
    [Fact]
    public void Normal_launch_rechecks_its_page_and_original_console_selection()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string method = view[view.IndexOf("private async Task LaunchAsync(", StringComparison.Ordinal)
            ..view.IndexOf("private async Task SwitchAsync()", StringComparison.Ordinal)];
        Assert.Contains("_focusEpoch == pageEpoch", method);
        Assert.Contains("tv.SameAs(CurrentTvSelection())", method);
        Assert.Contains("if (!SameTarget())", method);
        Assert.Contains("LaunchAsync(mode, displayId, _lifetime.Token, explicitRequest: true)", method);
        Assert.Contains("receipt.Mode != mode", method);
        Assert.Contains("var receipt = result.Value;", method);
        Assert.Contains("if (!sameTarget || !result.Succeeded || receipt is not { Ok: true, Outcome: \"started\" or \"already-running\" }", method);
        Assert.Contains("if (PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(receipt) is { } anchor)\n"
            + "                    App.MainWin?.BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);", method);
        Assert.Contains("if (IsCurrent() && SameTarget()) _closeDialog();", method);
        int busy = method.IndexOf("SetBusy(true)", StringComparison.Ordinal);
        int preflight = method.IndexOf("await ReadActionStatusAsync()", StringComparison.Ordinal);
        int ownerCheck = method.IndexOf("if (!IsCurrent()) return;", preflight, StringComparison.Ordinal);
        int targetCheck = method.IndexOf("if (!SameTarget())", ownerCheck, StringComparison.Ordinal);
        int launch = method.IndexOf("await PlayniteClient.Current.LaunchAsync(", targetCheck, StringComparison.Ordinal);
        int completionOwnerCheck = method.IndexOf("if (!IsCurrent()) return;", launch, StringComparison.Ordinal);
        int stillSameTarget = method.IndexOf("bool sameTarget = SameTarget();", completionOwnerCheck, StringComparison.Ordinal);
        int receiptGuard = method.IndexOf("if (!sameTarget || !result.Succeeded", stillSameTarget, StringComparison.Ordinal);
        int watch = method.IndexOf("ConfirmOwnedLaunchReturn(receipt)", receiptGuard, StringComparison.Ordinal);
        Assert.True(busy >= 0 && busy < preflight && preflight < ownerCheck && ownerCheck < targetCheck
            && targetCheck < launch && launch < completionOwnerCheck && completionOwnerCheck < stillSameTarget
            && stillSameTarget < receiptGuard && receiptGuard < watch);
    }

    [Theory]
    [InlineData("started", true, false, 8, true)]
    [InlineData("already-running", true, false, 8, true)]
    [InlineData("already-running", false, false, 8, false)]
    [InlineData("refused", true, false, 8, false)]
    [InlineData("started", true, true, 8, false)]
    [InlineData("started", true, false, -1, false)]
    public void Only_the_exact_admissible_receipt_anchor_is_forwarded(
        string outcome, bool owned, bool missingEpoch, long counter, bool accepted)
    {
        var nativeReply = new PlayniteOwnedLaunchReturnAnchor(missingEpoch ? Guid.Empty : Guid.NewGuid(), counter);
        var reply = new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = outcome, Mode = PlayniteModes.Console,
            ExistingProcessOwnedByPaRuX = owned, OwnedLaunchReturnAnchor = nativeReply
        };
        var anchor = PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(reply);
        if (accepted) Assert.Same(nativeReply, anchor);
        else Assert.Null(anchor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_counter_only_counts_for_the_exact_accepted_launcher_epoch(bool replaced)
    {
        Guid launchedEpoch = Guid.NewGuid();
        var anchor = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(
            PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(new()
            {
                Ok = true, Outcome = "started", Mode = PlayniteModes.Console, ExistingProcessOwnedByPaRuX = true,
                OwnedLaunchReturnAnchor = new(launchedEpoch, 7)
            }));
        var result = await PlayniteReturnWatcher.RunAsync(
            _ => Task.FromResult<PlayniteStatusDto?>(new()
            {
                Session = new()
                {
                    LauncherEpoch = replaced ? Guid.NewGuid() : launchedEpoch,
                    ProcessObservationSequence = 1, PaRuXLaunchedClosedCounter = 8
                }
            }),
            (_, _) => Task.CompletedTask, () => false, _ => { },
            anchor.BeforeCloseCounter, true, false, false, "fixture return",
            TimeSpan.Zero, maxIdle: 1, expectedLauncherEpoch: anchor.LauncherEpoch);
        Assert.Equal(replaced ? PlayniteReturnWatchOutcome.Cancelled : PlayniteReturnWatchOutcome.Returned, result);
    }

    [Fact]
    public void A_failed_optional_tv_read_updates_instead_of_leaving_the_previous_badge_visible()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string method = view[view.IndexOf("private async Task RefreshAsync(", StringComparison.Ordinal)
            ..view.IndexOf("private static PlayniteLauncherTvObservation.Selection CurrentTvSelection()", StringComparison.Ordinal)];
        int read = method.IndexOf("GetDisplayTopologyAsync(_lifetime.Token)", StringComparison.Ordinal);
        int failure = method.IndexOf("catch (Exception ex) when (!_lifetime.IsCancellationRequested", StringComparison.Ordinal);
        int observe = method.IndexOf("_tvObservation.CompleteProbe(ticket, CurrentTvSelection(), snapshot)", StringComparison.Ordinal);
        int render = method.IndexOf("Render();", StringComparison.Ordinal);
        Assert.True(read >= 0 && read < failure && failure < observe && observe < render);
    }

    [Fact]
    public void A_new_launcher_refresh_retires_older_results_and_replaces_its_optional_tv_probe()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("_timer.Tick += (_, _) => PollStatus();", view);
        Assert.Contains("_refreshesInFlight == 0) _ = RefreshAsync();", view);
        int start = view.IndexOf("private async Task RefreshAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private static PlayniteLauncherTvObservation.Selection CurrentTvSelection()", start, StringComparison.Ordinal);
        string method = view[start..end];
        Assert.Contains("revision == _refreshRevision", method);
        Assert.Contains("if (_tvObservation.AbandonPendingProbe()) _tick = 0;", method);
        int lastGuard = method.LastIndexOf("if (!IsCurrent()) return;", StringComparison.Ordinal);
        int status = method.IndexOf("_status = status.Value;", StringComparison.Ordinal);
        // df1605d70: the streaming observation is kept only while it still belongs to the current Core.
        int streaming = method.IndexOf("_streamingReview = streamingReview?.OwnsCurrentCore() == true ? streamingReview : null;", StringComparison.Ordinal);
        int publish = method.IndexOf("Render();", StringComparison.Ordinal);
        Assert.True(lastGuard >= 0 && lastGuard < status && status < streaming && streaming < publish);
        Assert.True(method.IndexOf("Render(preferenceReadback: true)", StringComparison.Ordinal) > streaming);
    }
    [Fact]
    public void Preference_save_has_one_in_flight_snapshot_and_requires_a_new_readback()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string method = view[view.IndexOf("private async Task SaveAsync(Control origin)", StringComparison.Ordinal)
            ..view.IndexOf("// ---- shortcuts", view.IndexOf("private async Task SaveAsync(Control origin)", StringComparison.Ordinal), StringComparison.Ordinal)];
        Assert.Contains("_disposed || _savingPreferences", method);
        Assert.Contains("if (!_busy && !_savingPreferences && _refreshesInFlight == 0) _ = RefreshAsync();", view);
        Assert.Contains("if (_disposed || (_savingPreferences && !preferenceReadback)) return;", view);
        Assert.Contains("!_disposed && !_busy && !_savingPreferences", view);
        Assert.Contains("_yield, _onlyTv, _return, _startup, _startMode, _fallback", view);
        Assert.Contains("!_disposed && !_savingPreferences && _reviewedPreferences is not null", view);
        int acquire = method.IndexOf("_savingPreferences = true;", StringComparison.Ordinal);
        int retirePoll = method.IndexOf("_refreshRevision++;", StringComparison.Ordinal);
        int disable = method.IndexOf("UpdatePreferenceControlAvailability();", StringComparison.Ordinal);
        int send = method.IndexOf("await PlayniteClient.Current.SaveReviewedSettingsAsync", StringComparison.Ordinal);
        int clear = method.IndexOf("_reviewedPreferences = null;", StringComparison.Ordinal);
        int readback = method.IndexOf("await RefreshAsync(preferenceReadback: true);", StringComparison.Ordinal);
        int verify = method.IndexOf("acknowledged && _reviewedPreferences == desired", StringComparison.Ordinal);
        int release = method.IndexOf("_savingPreferences = false;", StringComparison.Ordinal);
        Assert.True(acquire >= 0 && acquire < retirePoll && retirePoll < disable && disable < send
            && send < clear && clear < readback && readback < verify && verify < release);
    }

    [Fact]
    public void Preference_focus_rescue_binds_the_input_origin_and_the_foremost_live_launcher()
    {
        const string viewPath = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        Assert.Contains("_startMode.SelectionChanged += async (_, _) => await SaveAsync(_startMode);", view);
        Assert.Contains("_fallback.SelectionChanged += async (_, _) => await SaveAsync(_fallback);", view);
        Assert.Contains("t.Toggled += async (_, _) => await SaveAsync(t);", view);
        Assert.Contains("ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), combo)", view);
        Assert.Contains("saveFocusEpoch == _preferenceSaveFocusEpoch", view);
        Assert.Contains("stillOwnsFocus: StillOwnsFocus, exactPreferred: restoreFocus", view);
        Assert.Contains("ShouldApply(epoch, _focusEpoch, _disposed, rescueOnly, hasValidFocus)", view);
        Assert.Contains("ReferenceEquals(control.XamlRoot, xamlRoot) && IsInside(control, target)", view);

        string host = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.PlayniteLauncher.cs"));
        int ownership = host.IndexOf("bool MayPlaceLauncherFocus()", StringComparison.Ordinal);
        int callback = host.IndexOf("RequestControllerSettings, MayPlaceLauncherFocus);", StringComparison.Ordinal);
        Assert.True(ownership >= 0 && callback > ownership);
        string path = host[ownership..callback];
        Assert.Contains("ReferenceEquals(_plSurface, surface)", path);
        Assert.Contains("ReferenceEquals(_plDialog, dialog)", path);
        Assert.Contains("!IsConsoleLauncherForeground()", path);
        Assert.Contains("var (scope, _) = ConsoleFocusScope();", path);
        Assert.Contains("ReferenceEquals(element, scope)", path);
    }

    [Fact]
    public void A_tv_repaint_never_publishes_cached_preferences()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int render = view.IndexOf("private void Render(", StringComparison.Ordinal);
        Assert.True(render >= 0);
        int end = view.IndexOf("private static void Select(", render, StringComparison.Ordinal);
        Assert.True(end > render);
        string body = view[render..end];
        int tvRow = body.IndexOf("Row(\"Tv\",", StringComparison.Ordinal);
        int gate = body.IndexOf("if (!publishPreferences || (_savingPreferences && !preferenceReadback)) return;", StringComparison.Ordinal);
        int controls = body.IndexOf("_yield.IsOn = st.Settings.AiYieldEnabled;", StringComparison.Ordinal);
        int publish = body.IndexOf("_reviewedPreferences = PlayniteReviewedPreferences.Capture(st.Settings);", StringComparison.Ordinal);
        Assert.True(tvRow >= 0 && tvRow < gate && gate < controls && controls < publish);
        int tvCallback = view.IndexOf("private void OnTvSettingsChanged(", StringComparison.Ordinal);
        Assert.True(tvCallback >= 0);
        string callback = view[tvCallback..view.IndexOf("private void Row(", tvCallback, StringComparison.Ordinal)];
        Assert.Contains("Render(preferenceReadback: false, publishPreferences: false);", callback);
        Assert.DoesNotContain("Render();", callback);
        Assert.Contains("if (preferenceReadback) Render(preferenceReadback: true);", view);
        Assert.Equal(1, view.Split("Render(preferenceReadback: true)", StringSplitOptions.None).Length - 1);
    }

}
