using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteTvConnectionRecoverySourceTests
{
    private static string Read(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", file));
    }

    private static string Slice(string source, string from, string to)
    {
        int first = source.IndexOf(from, StringComparison.Ordinal);
        Assert.True(first >= 0);
        int last = source.IndexOf(to, first + from.Length, StringComparison.Ordinal);
        Assert.True(last > first);
        return source[first..last];
    }

    [Fact]
    public void Only_the_current_stopped_watcher_can_cancel_its_probe_and_offer_recovery()
    {
        string source = Read("MainWindow.PlayniteTvConnection.cs");
        string stopped = Slice(source, "private void OnTvWatcherStopped(", "private void OnTvInitialEnumerationCompleted");
        Assert.Contains("if (_tvConnectionWatcher != sender) return;", stopped);
        Assert.Contains("ReleasePlayniteTvConnectionWatcher(stopNative: false);", stopped);
        Assert.Contains("string.Equals(EligibleTvConnectionSelectionKey(), stoppedKey", stopped);
        string cleanup = source[source.IndexOf("private void ReleasePlayniteTvConnectionWatcher", StringComparison.Ordinal)..];
        Assert.Contains("_tvConnectionProbe?.Cancel();", cleanup);
        Assert.Contains("_tvConnectionGate.Reset();", cleanup);
        Assert.Contains("watcher.Stopped -= OnTvWatcherStopped;", cleanup);
        Assert.Contains("if (!stopNative) return;", cleanup);
    }

    [Fact]
    public void Recovery_requires_existing_authority_and_exact_failed_selection_and_only_rebaselines()
    {
        string source = Read("MainWindow.PlayniteTvConnection.cs");
        string eligibility = Slice(source, "private string? EligibleTvConnectionSelectionKey()", "private void ReconcilePlayniteTvConnectionObserver()");
        Assert.Contains("App.IsShuttingDown || CorporateMode.IsActive", eligibility);
        // 4a124f76d: eligibility reads the committed preference key, which holds the same opt-in and TV rules.
        Assert.Contains("return SettingsStore.Current.CommittedTvConnection.SelectionKey;", eligibility);
        string store = Read("Services/SettingsStore.cs");
        string key = Slice(store, "internal static string? TvConnectionSelectionKey(", "private bool CommitTvConnection(");
        Assert.Contains("if (!enabled) return null;", key);
        Assert.Contains("entry.Selected && PlayniteTvConnectionGate.IsStrongDisplayId(entry.StableId)", key);
        Assert.Contains("TvConnectionSelectionKey(loaded.ConsoleStartOnTvConnection, loaded.ConsoleTvs)", store);
        Assert.Contains("string.Equals(EligibleTvConnectionSelectionKey(), failed, StringComparison.Ordinal)", eligibility);
        Assert.Contains("if (!CanRetryPlayniteTvConnectionObserver() || _tvAutomaticDispatchActive) return;", eligibility);
        Assert.DoesNotContain("TryStartPlayniteConsoleAsync", eligibility);
        Assert.DoesNotContain("SettingsStore.Current.Save", eligibility);
        string reconcile = Slice(source, "private void ReconcilePlayniteTvConnectionObserver()", "private void OnTvWatcherStopped");
        // 4a124f76d: only the same committed preference stays suppressed after a failure.
        Assert.Matches(@"if \(string\.Equals\(key, _tvFailedSelectionKey, StringComparison\.Ordinal\)\s*&& ReferenceEquals\(incarnation, _armedTvConnection\)\) return;", reconcile);
        string initial = Slice(source, "private void OnTvInitialEnumerationCompleted", "private void OnTvDisplayAdded");
        Assert.Contains("PlayniteTvProbeTrigger.ReadOnlyBaseline", initial);
    }

    [Fact]
    public void Retry_is_owner_visible_only_when_current_recovery_is_available()
    {
        string view = Read("Views/SettingsView.ConsoleDisplays.cs");
        Assert.Contains("_consoleTvObservedWindow?.RetryPlayniteTvConnectionObserver();", view);
        Assert.Contains("ConsoleTvConnectionRetry.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;", view);
        Assert.Contains("it does not open Playnite", view);
        Assert.Contains("window.TvConnectionObservationChanged -= RenderTvConnectionReadiness;", view);
        string xaml = Read("Views/SettingsView.xaml");
        Assert.Contains("Settings_ConsoleDisplays_RetryTvObservation_Button", xaml);
        Assert.Contains("Visibility=\"Collapsed\" Click=\"ConsoleTvConnectionRetry_Click\"", xaml);
    }
}
