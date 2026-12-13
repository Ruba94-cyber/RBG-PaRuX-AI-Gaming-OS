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
        Assert.Contains("expectedLauncherEpoch: observed.LauncherEpoch", method);
        Assert.Contains("if (IsCurrent() && SameTarget()) _closeDialog();", method);
        int busy = method.IndexOf("SetBusy(true)", StringComparison.Ordinal);
        Assert.True(busy >= 0 && busy < method.IndexOf("await ReadActionStatusAsync()", StringComparison.Ordinal));
    }
}
