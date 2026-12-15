using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingEditorReviewHandoffTests
{
    [Fact]
    public void Returned_worktree_must_name_the_exact_requested_task()
    {
        var receipt = new AgentDesktopWorktreeDto { TaskId = "task-a", WorktreePath = "synthetic-worktree" };
        Assert.Equal("synthetic-worktree", CodingEditorReviewHandoff.ExactWorktree("task-a", receipt));
        Assert.Null(CodingEditorReviewHandoff.ExactWorktree("task-b", receipt));
        Assert.Null(CodingEditorReviewHandoff.ExactWorktree("TASK-A", receipt));
        Assert.Null(CodingEditorReviewHandoff.ExactWorktree("task-a", null));
    }

    [Theory]
    [InlineData("no-retirement", true)]
    [InlineData("retired-before-read", false)]
    [InlineData("retired-after-read", false)]
    [InlineData("retired-during-local-check", false)]
    public async Task Editor_open_is_bound_to_the_original_review_lifetime(string at, bool shouldOpen)
    {
        var owner = new Conversation();
        var message = new ChatMessage { CodeTaskId = "task-a" };
        owner.Messages.Add(message);
        var anchor = new object();
        var review = new CodingSelectiveHunkReviewOwnership(owner, message, "task-a", anchor);
        int opened = 0;
        bool IsCurrent() => review.Matches(owner, anchor);
        if (at == "retired-before-read") review.Invalidate();
        var outcome = await CodingEditorReviewHandoff.OpenAsync("task-a", IsCurrent, task =>
        {
            Assert.Equal("task-a", task);
            Assert.NotEqual("retired-before-read", at);
            if (at == "retired-after-read") review.Invalidate(); // Same object later is still retired.
            return Task.FromResult<string?>("synthetic-worktree");
        }, path =>
        {
            Assert.Equal("synthetic-worktree", path);
            Assert.NotEqual("retired-after-read", at);
            if (at == "retired-during-local-check") review.Invalidate();
            return true;
        }, path =>
        {
            Assert.Equal("synthetic-worktree", path);
            opened++;
            return true;
        });
        Assert.Equal(shouldOpen ? CodingEditorReviewHandoff.Outcome.Opened : CodingEditorReviewHandoff.Outcome.Retired, outcome);
        Assert.Equal(shouldOpen ? 1 : 0, opened);
    }

    [Fact]
    public void Existing_VS_Code_buttons_share_the_owned_review_handoff()
    {
        string file = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, file))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, file));
        foreach (string name in new[] { "reviewUnverified", "vsCodeButton", "vsCodeLive" })
            Assert.Contains($"OpenCodingReviewInEditorAsync(message, {name});", view);
        int start = view.IndexOf("private async Task OpenCodingReviewInEditorAsync", StringComparison.Ordinal);
        string handoff = view[start..view.IndexOf("private static bool StartConfiguredVsCode", start, StringComparison.Ordinal)];
        Assert.Contains("session.ConversationChanged += owner.Invalidate", handoff);
        Assert.Contains("origin.Unloaded += OnAnchorUnloaded", handoff);
        Assert.Contains("session.ConversationChanged -= owner.Invalidate", handoff);
        Assert.Contains("CodingEditorReviewHandoff.ExactWorktree(taskId, desktop)", handoff);
        Assert.DoesNotContain("Process.Start", handoff);
    }
}
