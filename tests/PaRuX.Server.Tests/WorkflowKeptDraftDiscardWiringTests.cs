using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowKeptDraftDiscardWiringTests
{
    [Fact]
    public void The_discard_confirmation_can_only_consume_the_exact_slot_during_its_continuous_visit()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("discardDraft.Click += async (_, _) => await ConfirmDiscardKeptDraftAsync(discardDraft);", view);
        int start = view.IndexOf("private async Task ConfirmDiscardKeptDraftAsync(Button origin)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private bool ReplaceKeptEditorDraft(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string method = view[start..end];
        int before = method.IndexOf("RegisterPropertyChangedCallback(VisibilityProperty", StringComparison.Ordinal);
        int awaitApproval = method.IndexOf("await confirm.ShowAsync()", StringComparison.Ordinal);
        int replace = method.IndexOf("ReplaceKeptEditorDraft(kept, null);", StringComparison.Ordinal);
        Assert.True(before >= 0 && awaitApproval > before && replace > awaitApproval);
        Assert.Contains("IsLoaded && origin.IsLoaded && Visibility == Visibility.Visible", method);
        Assert.Contains("ReferenceEquals(origin.XamlRoot, root)", method);
        Assert.Contains("ReferenceEquals(_keptEditorDraft, kept)", method);
        Assert.Contains("Retire(object sender, RoutedEventArgs args) => retired = true;", method);
        Assert.Contains("if (Visibility != Visibility.Visible) retired = true;", method);
        Assert.Contains("Unloaded += Retire;", method);
        Assert.Contains("origin.Unloaded += Retire;", method);
        Assert.Contains("ContentDialogResult.Primary && OwnsPrompt()", method);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, visibility);", method);
        Assert.DoesNotContain("WorkflowClient", method, StringComparison.Ordinal);
    }
}
