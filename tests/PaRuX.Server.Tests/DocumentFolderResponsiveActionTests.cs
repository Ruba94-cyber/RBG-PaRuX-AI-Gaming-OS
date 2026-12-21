using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentFolderResponsiveActionTests
{
    [Fact]
    public void Folder_actions_fit_the_card_without_changing_action_bindings_or_order()
    {
        string view = Read("src/PaRuX.App/Views/DocumentSearchView.cs");
        int begin = view.IndexOf("private FolderRowUi FolderRow(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task ReviewFolderRemovalAsync(", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string row = view[begin..end];
        InOrder(row, "row.Actions = new MediaOutputActionPanel()", "panel.Children.Add(row.Actions)",
            "SetFolderActionLabel(button, text)", "AutomationProperties.SetAutomationId(button, autoId + \"_\" + id)",
            "\"DocSearch_Resume\", () => RequestControlAsync(pause ? \"pause\" : \"resume\"), refresh: false",
            "\"DocSearch_Cancel\", () => RequestControlAsync(\"stop\"), refresh: false",
            "row.Actions.Children.Add(pauseResume)", "row.Actions.Children.Add(stop)",
            "async Task RequestControlAsync(string action)",
            "if (!OwnsVisibleControl() || row.RunControlPending is not null",
            "ControlReviewedFolderAsync(exactCore, identity, review, bound,",
            "action, OwnsVisibleControl, CancellationToken.None)",
            "if (!OwnsVisibleControl() || row.RunControlPending != pending) return;",
            "\"DocSearch_Remove\"", "ReviewFolderRemovalAsync(row, id, source.FolderPath, source.AddedUtc)");
        Assert.Contains("row.ActionRevision == bound && row.RunControlReview == review", row);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == exactCore", row);
        Assert.DoesNotContain("SetRunPausedAsync", row);
        Assert.DoesNotContain("CancelRunAsync", row);
        Assert.Contains("row.Actions.Children.Clear()", row); // Only the existing status/receipt update repopulates controls.
        Assert.Contains("button.IsEnabled = false;", row);
        Assert.Contains("button.IsEnabled = true;", row);
        Assert.DoesNotContain("SizeChanged", row);
        Assert.DoesNotContain(".Focus(", row);
    }

    [Fact]
    public void Indexed_folder_pager_keeps_both_original_buttons_and_wraps_the_page_count()
    {
        string view = Read("src/PaRuX.App/Views/DocumentSearchView.cs");
        int begin = view.IndexOf("root.Children.Add(_folders);", StringComparison.Ordinal);
        int end = view.IndexOf("_folderFilterDelay.Tick +=", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string pager = view[begin..end];
        InOrder(pager, "var pager = new MediaOutputActionPanel()", "SetFolderActionLabel(_previousFolderPage,",
            "SetFolderActionLabel(_nextFolderPage,", "_folderPageText.TextWrapping = TextWrapping.Wrap",
            "DocSearch_PrevFolderPage_Button", "DocSearch_NextFolderPage_Button",
            "NavigateFolderPageAsync(_previousFolderPage, -1)", "NavigateFolderPageAsync(_nextFolderPage, 1)",
            "pager.Children.Add(_previousFolderPage)", "pager.Children.Add(_folderPageText)",
            "pager.Children.Add(_nextFolderPage)", "root.Children.Add(pager)");
        Assert.DoesNotContain(".Focus(", pager);
        Assert.DoesNotContain("IsEnabled =", pager);

        int start = view.IndexOf("private static void SetFolderActionLabel(", StringComparison.Ordinal);
        int finish = view.IndexOf("private FolderRowUi FolderRow(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && finish > start);
        InOrder(view[start..finish], "new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }",
            "AutomationProperties.SetName(button, text)");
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

    private static string Read(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
