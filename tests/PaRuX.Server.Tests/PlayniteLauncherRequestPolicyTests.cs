using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherRequestPolicyTests
{
    [Theory]
    [InlineData(PlayniteLauncherAction.Console, true, 0, true, 0, 0, 0)]
    [InlineData(PlayniteLauncherAction.Console, true, 1, true, 1, 0, 0)]
    [InlineData(PlayniteLauncherAction.Console, true, 2, true, 1, 1, 0)]
    [InlineData(PlayniteLauncherAction.Console, true, 0, false, 1, 1, 1)]
    [InlineData(PlayniteLauncherAction.Console, false, 0, true, 1, 0, 1)]
    [InlineData(PlayniteLauncherAction.Desktop, true, 0, true, 1, 0, 1)]
    [InlineData(PlayniteLauncherAction.Open, true, 0, true, 0, 0, 1)]
    public async Task Repeated_console_noops_preserve_manual_setup_and_foreground_admission(PlayniteLauncherAction action,
        bool explicitRequest, int handoffBeginsAt, bool owned, int reads, int dispatches, int foregrounds)
    {
        int read = 0, dispatch = 0, foreground = 0;
        bool active = handoffBeginsAt == 0;
        const long epoch = 8;
        long owner = owned ? epoch : 0;
        bool Handled() => PlayniteLauncherForegroundPolicy.AlreadyHandledConsoleRequest(action, explicitRequest, active, epoch, owner);
        async Task Exercise()
        {
            if (Handled()) return;
            if (PlayniteLauncherForegroundPolicy.RequiresGamePreflight(action))
            {
                read++;
                await Task.Yield();
                active |= handoffBeginsAt == 1;
                if (Handled()) return;
            }
            if (explicitRequest && action == PlayniteLauncherAction.Console)
            {
                dispatch++; // inert direct request reports unavailable
                await Task.Yield();
                active |= handoffBeginsAt == 2;
            }
            if (Handled()) return;
            foreground++;
        }
        await Exercise();
        Assert.Equal((reads, dispatches, foregrounds), (read, dispatch, foreground));
        Assert.False(PlayniteLauncherForegroundPolicy.AlreadyHandledConsoleRequest(
            PlayniteLauncherAction.Console, true, true, epoch, epoch - 1));
        Assert.False(PlayniteLauncherForegroundPolicy.AlreadyHandledConsoleRequest(
            PlayniteLauncherAction.Console, true, true, 0, 0));
    }

    [Fact]
    public void Repeat_noops_are_checked_before_async_and_foreground_and_only_capture_an_exact_owned_anchor()
    {
        const string relative = "src/PaRuX.App/MainWindow.PlayniteLauncher.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int first = view.IndexOf("if (AlreadyHandledConsoleRequest()) return;", StringComparison.Ordinal);
        int borrow = view.IndexOf("var requestedSurface = _plSurface;", StringComparison.Ordinal);
        int read = view.IndexOf("await PlayniteClient.Current.GetStatusAsync();", StringComparison.Ordinal);
        int afterRead = view.IndexOf("|| AlreadyHandledConsoleRequest()) return;", read, StringComparison.Ordinal);
        int direct = view.IndexOf("await TryDirectPlayniteConsoleAsync()", afterRead, StringComparison.Ordinal);
        int stillSafe = view.IndexOf("&& !CanChangePlayniteForeground()) return;", direct, StringComparison.Ordinal);
        int fallback = view.IndexOf("if (AlreadyHandledConsoleRequest()) return;", stillSafe, StringComparison.Ordinal);
        int foreground = view.IndexOf("PadBringForward();", fallback, StringComparison.Ordinal);
        Assert.True(first >= 0 && first < borrow && borrow < read && read < afterRead
            && afterRead < direct && direct < stillSafe && stillSafe < fallback && fallback < foreground);

        string startup = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.PlayniteStartup.cs"));
        int exact = startup.IndexOf("PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(result.Value)", StringComparison.Ordinal);
        int publish = startup.IndexOf("Volatile.Write(ref _ownedPlayniteConsoleHandoffEpoch, anchor is not null ? foregroundEpoch : 0);", StringComparison.Ordinal);
        int activate = startup.IndexOf("_playniteConsoleHandoffActive = true;", StringComparison.Ordinal);
        int restore = startup.IndexOf("Task.WhenAll(powerRestore, gameBarRestore)", StringComparison.Ordinal);
        int retire = startup.IndexOf("Volatile.Write(ref _ownedPlayniteConsoleHandoffEpoch, 0);", StringComparison.Ordinal);
        Assert.True(exact >= 0 && publish > exact && activate > publish && restore > activate && retire > restore);
    }

    [Fact]
    public void A_free_launcher_gate_starts_one_request()
    {
        Assert.Equal(PlayniteLauncherRequestDisposition.Start,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: false, opening: false, closing: false));
    }

    [Fact]
    public void A_request_during_async_opening_is_ignored_by_the_gate()
    {
        Assert.Equal(PlayniteLauncherRequestDisposition.Ignore,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: false, opening: true, closing: false));
    }

    [Fact]
    public void An_open_surface_forwards_requests_unless_it_is_closing()
    {
        Assert.Equal(PlayniteLauncherRequestDisposition.ForwardToOpenSurface,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: true, opening: true, closing: false));
        Assert.Equal(PlayniteLauncherRequestDisposition.QueueLatest,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: true, opening: true, closing: true));
    }
    [Fact]
    public void Forwarded_preflight_stays_on_the_exact_launcher_visit_before_foreground_or_dispatch()
    {
        const string relative = "src/PaRuX.App/MainWindow.PlayniteLauncher.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int begin = view.IndexOf("internal async Task ShowPlayniteLauncherAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private void CleanupPlayniteLauncherSurface(", begin, StringComparison.Ordinal);
        string handler = view[begin..end];
        int capture = handler.IndexOf("var requestedSurface = _plSurface;", StringComparison.Ordinal);
        int preflight = handler.IndexOf("await PlayniteClient.Current.GetStatusAsync();", StringComparison.Ordinal);
        int foreground = handler.IndexOf("PadBringForward();", StringComparison.Ordinal);
        int dispatch = handler.IndexOf("await open.RunAsync(action, fromRequest);", StringComparison.Ordinal);
        Assert.True(capture >= 0 && preflight > capture && foreground > preflight && dispatch > foreground);
        Assert.Contains("ReferenceEquals(_plSurface, requestedSurface)", handler[capture..preflight]);
        Assert.Contains("Volatile.Read(ref _playniteLauncherClosing) == 0", handler[capture..preflight]);
        Assert.Contains("if (!BorrowedVisitIsCurrent()", handler[preflight..foreground]);
        Assert.Contains("if (!BorrowedVisitIsCurrent()", handler[foreground..dispatch]);
        Assert.Contains("PlayniteLauncherRequestDisposition.QueueLatest", handler[capture..preflight]);
        int closing = handler.IndexOf("dialog.Closing +=", StringComparison.Ordinal);
        int opened = handler.IndexOf("dialog.Opened +=", StringComparison.Ordinal);
        Assert.True(closing >= 0 && opened > closing);
        string closingHandler = handler[closing..opened];
        int owner = closingHandler.IndexOf("!ReferenceEquals(_plSurface, surface) || !ReferenceEquals(_plDialog, dialog)", StringComparison.Ordinal);
        int back = closingHandler.IndexOf("surface.TryBack()) args.Cancel = true;", StringComparison.Ordinal);
        int fence = closingHandler.IndexOf("if (!args.Cancel) Interlocked.Exchange(ref _playniteLauncherClosing, 1);", StringComparison.Ordinal);
        Assert.True(owner >= 0 && back > owner && fence > back);
    }

    [Fact]
    public void Opened_focus_stays_with_the_live_launcher_dialog()
    {
        const string relative = "src/PaRuX.App/MainWindow.PlayniteLauncher.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int begin = view.IndexOf("dialog.Opened +=", StringComparison.Ordinal);
        int end = view.IndexOf("_plSurface = surface;", begin, StringComparison.Ordinal);
        string handler = view[begin..end];
        int focus = handler.IndexOf("FindFirstFocusableElement(surface.Root)", StringComparison.Ordinal);
        Assert.True(focus > 0);
        string guard = handler[..focus];
        Assert.Contains("App.IsShuttingDown", guard);
        Assert.Contains("!ReferenceEquals(_plSurface, surface)", guard);
        Assert.Contains("!ReferenceEquals(_plDialog, dialog)", guard);
        Assert.Contains("Volatile.Read(ref _playniteLauncherClosing) != 0) return;", guard);
    }
}
