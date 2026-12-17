using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveRestoreVisitWiringTests
{
    [Fact]
    public void Restore_rechecks_the_exact_view_after_read_and_after_confirmation_before_existing_dispatch()
    {
        string source = ViewSource();
        int a = source.IndexOf("private async Task RestoreAsync(", StringComparison.Ordinal);
        int b = source.IndexOf("private async Task VerifyAsync(", a, StringComparison.Ordinal);
        string view = source[a..b];
        InOrder(view,
            "using var visit = RestoreReviewVisit.Capture(this, target);",
            "if (visit is null) return;",
            "await GamingOrchestratorClient.Current.PlanGameSaveRestoreAsync",
            "_operation.Token.ThrowIfCancellationRequested();",
            "if (!visit.IsCurrent())",
            "GameSaveHookPresenter.CaptureRestoreReview(plan.Value, id)",
            "await confirmation.ShowAsync() != ContentDialogResult.Primary",
            "if (!visit.IsCurrent())",
            "return;",
            "requestStarted = true;",
            "await GamingOrchestratorClient.Current.RestoreGameSaveAsync",
            "GameSaveHookPresenter.RestoreOutcome(result, Italian)");
        int dispatch = view.IndexOf("await GamingOrchestratorClient.Current.RestoreGameSaveAsync", StringComparison.Ordinal);
        Assert.DoesNotContain("visit.IsCurrent()", view[dispatch..]);
        Assert.Contains("RestoreUnconfirmedOutcome(requestStarted, Italian)", view[dispatch..]);
    }

    [Fact]
    public void Restore_view_witness_retires_on_target_or_ancestor_lifetime_changes_and_detaches_all_handlers()
    {
        string source = ViewSource();
        int a = source.IndexOf("private sealed class RestoreReviewVisit", StringComparison.Ordinal);
        int b = source.IndexOf("private async Task RestoreAsync(", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        string witness = source[a..b];
        Assert.Contains("ReferenceEquals(_panel.XamlRoot, _root)", witness);
        Assert.Contains("ReferenceEquals(current[i], _chain[i])", witness);
        Assert.Contains("Watch(element, UIElement.VisibilityProperty)", witness);
        Assert.Contains("Watch(element, Expander.IsExpandedProperty)", witness);
        Assert.Contains("element is Expander { IsExpanded: false }", witness);
        Assert.Contains("element is UIElement { Visibility: not Visibility.Visible }", witness);
        Assert.Contains("_panel.Unloaded += OnUnloaded;", witness);
        Assert.Contains("_panel._source.TextChanged += OnTargetChanged;", witness);
        Assert.Contains("_panel.Unloaded -= OnUnloaded;", witness);
        Assert.Contains("_panel._source.TextChanged -= OnTargetChanged;", witness);
        Assert.Contains("UnregisterPropertyChangedCallback(property, key)", witness);
        Assert.DoesNotContain("GamingOrchestratorClient", witness);
    }

    private static string ViewSource()
    {
        const string relative = "src/PaRuX.App/Views/GameSaveBackupPanel.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative))) directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relative));
    }

    private static void InOrder(string view, params string[] probes)
    {
        int position = 0;
        foreach (string probe in probes)
        {
            int found = view.IndexOf(probe, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing ordered source marker: " + probe);
            position = found + probe.Length;
        }
    }
}
