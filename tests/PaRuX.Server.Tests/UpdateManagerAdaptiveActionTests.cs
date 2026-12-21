using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class UpdateManagerAdaptiveActionTests
{
    [Theory]
    [InlineData(844, true, true)]
    [InlineData(843, true, false)]
    [InlineData(624, false, true)]
    [InlineData(623, false, false)]
    [InlineData(240, true, false)]
    public void Measured_localized_update_actions_wrap_without_allowing_a_hidden_recovery_to_affect_width(
        double width, bool recoveryVisible, bool expectedOneRow)
    {
        double[] captions = recoveryVisible ? [215, 217, 212, 176] : [215, 217, 176];
        Assert.Equal(expectedOneRow, MediaGalleryActionLayout.FitsSingleRow(width, captions));
    }

    [Fact]
    public void Application_actions_reuse_the_measured_panel_and_keep_exact_dispatch_order()
    {
        string view = ReadView();
        string setup = Between(view, "private UIElement BuildUi()", "private async Task RefreshAsync()");
        InOrder(setup, "HorizontalScrollMode = ScrollMode.Disabled", "HorizontalContentAlignment = HorizontalAlignment.Stretch",
            "Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }",
            "AutomationProperties.SetName(button, text)");
        string app = Between(view, "private async Task<UpdateSectionReadState> RefreshAppAsync",
            "private void AddSavedStagedUpdateReview");
        InOrder(app, "var actions = new MediaOutputActionPanel()", "ReviewedMsiUpdate.Capture(release) is { } reviewed",
            "InstallAppUpdateAsync(reviewed, action)", "actions.Children.Add(install)",
            "UpdateManager_CheckStagedMsi_Button", "recover.Visibility = Visibility.Collapsed",
            "CheckStagedUpdateAsync(reviewed, action, checkStaged, evidence, ArmRecovery)",
            "if (recoveryRoot is not { } exactRoot) return;", "RecoverStagedUpdateAsync(reviewed, exactRoot, action",
            "actions.Children.Add(checkStaged)", "actions.Children.Add(recover)",
            "Launcher.LaunchUriAsync(releaseUri)", "actions.Children.Add(open)");
        Assert.DoesNotContain("SizeChanged", app);
        Assert.DoesNotContain(".Focus(", app);
    }

    [Fact]
    public void Managed_runtime_update_and_rollback_keep_the_same_ownership_gates()
    {
        string content = Between(ReadView(), "string? backend = Backend(component.Id);",
            "private async Task CheckRuntimeBuildsAsync");
        InOrder(content, "component.Ownership == ComponentOwnership.PARUX_MANAGED && backend != null",
            "var actions = new MediaOutputActionPanel()", "CheckRuntimeBuildsAsync(component, backend, action)",
            "if (PaRuX.Contracts.StoreEditionPolicy.AllowsExecutableDownloads) actions.Children.Add(update);",
            "component.Actions.Contains(\"rollback\")", "RollbackAsync(component, backend, action)",
            "actions.Children.Add(rollback)");
        Assert.DoesNotContain("SizeChanged", content);
        Assert.DoesNotContain(".Focus(", content);
    }

    [Fact]
    public void Saved_model_offer_buttons_keep_the_same_page_handlers_and_core_fence()
    {
        string view = ReadView();
        int start = view.IndexOf("private void AddSavedModelOffers", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string offers = view[start..];
        InOrder(offers, "UpdateManager_ReviewSavedModelOffers", "var navigation = new MediaOutputActionPanel()",
            "navigation.Children.Add(previous)", "navigation.Children.Add(next)",
            "previous.Click += (_, _) => RenderPage(page - 1);", "next.Click += (_, _) => RenderPage(page + 1);",
            "PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore",
            "SavedManagedModelOffers.Page(offers, requestedPage)", "previous.IsEnabled = page > 0;",
            "next.IsEnabled = last < offers.Count;");
        Assert.DoesNotContain("navigation.SizeChanged", offers);
    }

    private static string Between(string text, string start, string end)
    {
        int begin = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0, start);
        int finish = text.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin, end);
        return text[begin..finish];
    }

    private static void InOrder(string content, params string[] pieces)
    {
        int position = 0;
        foreach (string piece in pieces)
        {
            int found = content.IndexOf(piece, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing or out-of-order: " + piece);
            position = found + piece.Length;
        }
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/UpdateManagerView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
