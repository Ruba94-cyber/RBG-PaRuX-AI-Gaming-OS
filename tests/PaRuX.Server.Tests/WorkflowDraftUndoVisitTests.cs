using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftUndoVisitTests
{
    [Theory]
    [InlineData("undoDuplicate", "lastDuplicate", "ticket")]
    [InlineData("undoPriorityChange", "lastPriorityChange", "ticket")]
    [InlineData("undoReplacement", "lastReplacement", "ticket")]
    [InlineData("undoSplice", "lastSplice", "splice")]
    [InlineData("undoMove", "lastMove", "ticket")]
    public void Undo_must_check_current_idle_loaded_editor_before_touching_ticket(
        string button, string receipt, string variable)
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative)).Replace("\r\n", "\n");
        string callback = $"{button}.Click += (_, _) =>\n            {{";
        int start = view.IndexOf(callback, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string firstStatement = view[(start + callback.Length)..].TrimStart().Split('\n')[0].TrimEnd();

        Assert.Equal($"if (!RangeVisitCurrent() || !{button}.IsLoaded || {receipt} is not {{ }} {variable}) return;", firstStatement);
        Assert.Contains("bool RangeVisitCurrent() => !saving && !rangeVisitRetired && ReconnectVisitCurrent();", view);
        Assert.Contains("dialog.Closed += (_, _) => reconnectEditorOpen = false;", view);
        Assert.Contains("ReferenceEquals(XamlRoot, editorRoot) && RestoreIsCurrent()", view);
    }
}
