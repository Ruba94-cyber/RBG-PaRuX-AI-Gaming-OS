using System;
using System.IO;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalAutomationPreviewVisitTests
{
    [Fact]
    public void Same_root_does_not_restore_retired_or_replaced_preview()
    {
        var gate = new GoalAutomationPreviewVisit();
        object root = new();
        var original = gate.Begin(root);
        Assert.True(gate.Owns(original, root, true));
        Assert.False(gate.Owns(original, root, false));
        Assert.False(gate.Owns(original, new object(), true));
        gate.Retire();
        Assert.False(gate.Owns(original, root, true));
        var replacement = gate.Begin(root);
        Assert.False(gate.Owns(original, root, true));
        Assert.True(gate.Owns(replacement, root, true));
    }

    [Fact]
    public void Goal_and_source_dialog_boundaries_refuse_late_approval_before_any_existing_action()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        Assert.Contains("Unloaded += (_, _) => _goalPreviewVisits.Retire();", view);
        Assert.Contains("if (Visibility != Visibility.Visible) _goalPreviewVisits.Retire();", view);
        Assert.Contains("if (await prompt.ShowAsync() != ContentDialogResult.Primary || !OwnsPreview()) return;", view);
        Assert.Contains("&& OwnsPreview() && draft.WantsPublicResearch)", view);
        Assert.Contains("CollectGoalSourcesAsync(draft.Goal, root, OwnsPreview)", view);
        int check = view.IndexOf("if (!ownsPreview() || choice is not", StringComparison.Ordinal);
        int approval = view.IndexOf("WorkflowClient.Current.SaveGoalResearchDraftApprovalAsync", StringComparison.Ordinal);
        int collect = view.IndexOf("WorkflowClient.Current.CollectGoalSourcesAsync", StringComparison.Ordinal);
        Assert.True(check >= 0 && approval > check && collect > check);
    }
}
