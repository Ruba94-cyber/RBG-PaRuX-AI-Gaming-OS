using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleComponentsReviewSourceTests
{
    [Fact]
    public void Optional_component_reviews_retire_when_hidden_and_cannot_cancel_a_global_install()
    {
        const string relative = "src/PaRuX.App/Views/ConsoleComponentsPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Root.Unloaded +=", view);
        Assert.Contains("VisualTreeHelper.GetParent(node)", view);
        Assert.Contains("UnregisterPropertyChangedCallback", view);
        Assert.Contains("revision != _reviewRevision", view);
        Assert.Contains("() => InstallThemeAsync(plan)", view);
        Assert.Contains("PlayniteSetupFlow.InstallAsync(plan,", view);
        Assert.DoesNotContain("CancelThemeInstallAsync(", view);
    }
    [Fact]
    public void Optional_theme_selection_keeps_the_reviewed_fingerprint_and_has_no_legacy_fallback()
    {
        string view = Read("src/PaRuX.App/Views/ConsoleComponentsPanel.cs");
        int begin = view.IndexOf("private void ReviewThemeSelection()", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string review = view[begin..view.IndexOf("private Task RestoreAsync", begin, StringComparison.Ordinal)];
        Assert.Contains("SelectionReview: string review", review);
        Assert.Contains("from {current} to {target}", review);
        Assert.Contains("SelectReviewedThemeAsync(review)", review);
        Assert.DoesNotContain("SelectThemeAsync(", view);
        string client = Read("src/PaRuX.App/Services/PlayniteClient.cs");
        Assert.Contains("Root + \"/theme/select-reviewed\"", client);
        Assert.Contains("Consent = true, SelectionReview = review", client);
        string server = Read("src/PaRuX.Server/Orchestration/Gaming/Playnite/PlayniteEndpoints.cs");
        int route = server.IndexOf("app.MapPost(theme + \"/select-reviewed\"", StringComparison.Ordinal);
        Assert.True(route >= 0);
        string guarded = server[route..server.IndexOf("app.MapPost(theme + \"/restore-selection\"", route, StringComparison.Ordinal)];
        Assert.Contains("svc.SelectReviewed(request)", guarded);
        Assert.Contains("RequireDesktopOwner()", guarded);
    }

    private static string Read(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }

}
