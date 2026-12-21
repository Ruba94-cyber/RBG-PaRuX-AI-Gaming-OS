using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateNamedOwnerHistoryFilterContractTests
{
    [Fact]
    public void The_owner_filter_projects_only_the_same_reviewed_account_snapshot()
    {
        string view = ReadView();
        int start = view.IndexOf("private async Task ShowNamedOwnerHistoryAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task ShowOwnNamedSecurityHistoryAsync", start, StringComparison.Ordinal);
        string method = view[start..end];
        After(method, "PaRuXServerController.TryReadReviewedCoreIdentity() == peer",
            "ReadNamedOwnerHistoryAtPeerAsync(peer, selection, account, visit.Token)",
            "if (!Current()) return;", "reviewed.State != CorporateNamedOwnerHistory.Reviewed",
            "var reviewedRows = new CorporateNamedOwnerEvent[reviewed.Events.Count]",
            "reviewedRows[i] = reviewed.Events[i]", "All recorded changes", "filter.SelectedIndex = 0",
            "AutomationLiveSetting.Polite", "void RenderFilter()", "if (retired) return;",
            "if (!Current()) { Scrub(); return; }", "filter.SelectedItem is not ComboBoxItem",
            "foreach (CorporateNamedOwnerEvent row in reviewedRows)",
            "if (chosen is not null && row.Event.Action != chosen) continue;",
            "row.Event.EventUtc:u", "No owner changes for this account in the reviewed window.",
            "No changes of this type in the reviewed window.", "recorded changes in this window",
            "filter.SelectionChanged += (_, _) => RenderFilter();", "visit.Token.Register(Scrub)");
        Assert.Equal(1, method.Split("ReadNamedOwnerHistoryAtPeerAsync(", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("Clipboard", method);
        Assert.DoesNotContain("new OwnerRecordsClient", method);
        Assert.DoesNotContain("OrderBy", method);
        Assert.DoesNotContain(".Focus(", method);
    }

    [Fact]
    public void Closing_or_retiring_the_owner_dialog_clears_its_presentation_without_touching_a_successor()
    {
        string view = ReadView();
        int start = view.IndexOf("private async Task ShowNamedOwnerHistoryAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task ShowOwnNamedSecurityHistoryAsync", start, StringComparison.Ordinal);
        string method = view[start..end];
        After(method, "void Scrub()", "if (retired) return;", "retired = true;", "reviewedRows = [];", "entries.Children.Clear();",
            "caption.Text = string.Empty;", "dialog.Title = string.Empty;", "dialog.Content = null;",
            "if (showing)", "dialog.Hide();");
        After(method, "visit.Token.Register(Scrub);", "if (retired || !Current()) return;",
            "await dialog.ShowAsync();", "finally", "showing = false;", "Scrub();");
        Assert.DoesNotContain("RetireNamedDesktopSession", method);
        Assert.DoesNotContain("_namedDesktopSession", method);
    }

    private static void After(string text, params string[] pieces)
    {
        int start = 0;
        foreach (string part in pieces)
        {
            int index = text.IndexOf(part, start, StringComparison.Ordinal);
            Assert.True(index >= 0, "Missing or out-of-order: " + part);
            start = index + part.Length;
        }
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.CorporateNamedAccounts.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }
}
