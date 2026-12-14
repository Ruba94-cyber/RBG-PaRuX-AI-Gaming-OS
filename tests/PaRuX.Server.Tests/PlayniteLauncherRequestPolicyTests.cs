using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherRequestPolicyTests
{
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
