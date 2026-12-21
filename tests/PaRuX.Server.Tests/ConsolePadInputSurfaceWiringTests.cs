using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsolePadInputSurfaceWiringTests
{
    [Fact]
    public void Direct_raw_and_XInput_dispatch_require_the_same_action_surface_before_and_after_each_edge()
    {
        string navigator = Source("Services/ConsoleRawPadNavigator.cs");
        Assert.Contains("DispatchOwned(visit, _translator.Feed(", navigator);
        Assert.Contains("DispatchOwned(visit, _xinputTranslators[slot].Feed(", navigator);
        string dispatch = Member(navigator, "private bool DispatchOwned(", "internal static string ObserveControllerConnections(");
        InOrder(dispatch, "var readScope = LauncherInteractionScope;", "RawPadInteractionScope? before = ReadScope();",
            "if (readScope is not null && before is null) return RetireBatch();",
            "if (!OwnsPoll(visit)) return false;", "if (!OwnsSurface()) return RetireBatch();",
            "Dispatch(@event);", "if (!OwnsSurface()) return RetireBatch();",
            "held.IsSame(current)", "&& IsCurrentVisit(visit)", "if (IsCurrentVisit(visit))",
            "_translator.Reset();", "foreach (var translator in _xinputTranslators) translator.Reset();");
        Assert.DoesNotContain("ResetXInput();", dispatch);
        Assert.DoesNotContain("SuspendObservation();", dispatch);
    }

    [Fact]
    public void Launcher_scope_binds_exact_page_window_root_and_frontmost_interactive_target()
    {
        string window = Source("MainWindow.PadNavigation.cs");
        Assert.Contains("LauncherInteractionScope = CaptureConsolePadInteractionScope;", window);
        InOrder(Member(window, "private RawPadInteractionScope? CaptureConsolePadInteractionScope()", "private bool IsConsoleLauncherForeground()"),
            "_plSurface is not { } surface", "_plDialog is not { IsLoaded: true } dialog",
            "dialog.XamlRoot is not { } windowRoot", "ReferenceEquals(surface.Root.XamlRoot, windowRoot)",
            "int pageVisit = surface.InputPageVisit;", "var (focusRoot, popup) = ConsoleFocusScope();",
            "ReferenceEquals(_plSurface, surface)", "ReferenceEquals(_plDialog, dialog)",
            "ReferenceEquals(dialog.XamlRoot, windowRoot)", "surface.InputPageVisit != pageVisit",
            "new RawPadInteractionScope(surface, pageVisit, windowRoot, focusRoot, popup)");
        Assert.Contains("internal int InputPageVisit => _focusEpoch;", Source("Views/PlayniteLauncherSurface.cs"));
    }

    private static void InOrder(string body, params string[] pieces)
    {
        int position = 0;
        foreach (string piece in pieces)
        {
            int found = body.IndexOf(piece, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing ordered source: " + piece);
            position = found + piece.Length;
        }
    }

    private static string Member(string text, string first, string last)
    {
        int start = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf(last, start, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static string Source(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, path));
    }
}
