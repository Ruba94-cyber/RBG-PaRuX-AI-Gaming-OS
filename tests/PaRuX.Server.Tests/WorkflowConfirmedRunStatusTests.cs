using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowConfirmedRunStatusTests
{
    private static WorkflowQueueIdentity Peer() =>
        new(new Uri("http://127.0.0.1:12345"), "fixture-owner", 123, 20, 21, "fixture-image", "fixture-bootstrap");

    private static WorkflowQueueAttempt Attempt() => new(Guid.NewGuid().ToString("N"), "fixture input", 3);
    private static WorkflowQueueSession.Receipt Receipt(WorkflowQueueAttempt attempt) => new(attempt.Nonce, attempt.WorkflowId,
        Enumerable.Range(0, attempt.StepCount).Select(_ => Guid.NewGuid().ToString("N")).ToList());

    // Exercise the new exact production method while letting the same fixture
    // show its absence on the previous source rather than only failing to compile.
    private static Task<IReadOnlyList<string?>?> Read(WorkflowQueueSession session, WorkflowQueueAttempt attempt,
        CancellationToken ct = default, TimeSpan? budget = null)
    {
        MethodInfo? method = typeof(WorkflowQueueSession).GetMethod("CheckRunAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (Task<IReadOnlyList<string?>?>)method.Invoke(session, [attempt, ct, budget])!;
    }

    [Fact]
    public async Task Reviews_only_the_frozen_confirmed_order_and_does_not_send_again()
    {
        var peer = Peer();
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        string[] exact = receipt.CreatedTaskIds!.ToArray();
        var queried = new List<string>();
        int sends = 0;
        var states = new[] { AgentTaskStatus.Completed, AgentTaskStatus.Running, AgentTaskStatus.Waiting };
        var session = new WorkflowQueueSession(peer, () => peer,
            (_, _, _, _) => { sends++; return Task.FromResult<WorkflowQueueSession.Receipt?>(receipt); },
            (identity, id, _) =>
            {
                Assert.Equal(peer, identity);
                var state = states[queried.Count];
                queried.Add(id);
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, state));
            });
        Assert.Null(await Read(session, attempt));
        Assert.True(await session.SendAsync(attempt, false, default));
        Assert.Null(await Read(session, Attempt()));
        receipt.CreatedTaskIds[1] = Guid.NewGuid().ToString("N");
        Assert.Equal(states, (await Read(session, attempt))!.ToArray());
        Assert.Equal(exact, queried);
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("unknown")]
    [InlineData("http")]
    public async Task A_missing_or_foreign_stage_does_not_get_inferred_or_cause_more_reads(string problem)
    {
        var peer = Peer();
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        int reads = 0;
        var session = new WorkflowQueueSession(peer, () => peer,
            (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(receipt),
            (_, id, _) =>
            {
                if (++reads == 1) return Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, "completed"));
                if (problem == "http") throw new System.Net.Http.HttpRequestException();
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(problem == "foreign"
                    ? new(receipt.CreatedTaskIds![0], "completed") : new(id, "Completed"));
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        Assert.Equal(new string?[] { "completed", null, null }, (await Read(session, attempt))!.ToArray());
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_or_retirement_cannot_publish_even_previously_confirmed_rows(bool retire)
    {
        var peer = Peer();
        var current = peer;
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        using var lifetime = new CancellationTokenSource();
        int reads = 0;
        var session = new WorkflowQueueSession(peer, () => current,
            (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(receipt),
            (_, id, _) =>
            {
                if (++reads == 2)
                {
                    if (retire) lifetime.Cancel();
                    else current = peer with { ProcessId = 777 };
                }
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, "completed"));
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        Assert.Null(await Read(session, attempt, lifetime.Token));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Bounded_run_check_rejects_late_evidence_and_excludes_other_checks()
    {
        var peer = Peer();
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var session = new WorkflowQueueSession(peer, () => peer,
            (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(receipt),
            async (_, id, deadline) =>
            {
                if (++reads == 1) return new(id, "completed");
                var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registered = deadline.Register(() => expired.TrySetResult());
                reading.TrySetResult();
                await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return new(id, "running");
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        var pending = Read(session, attempt, budget: TimeSpan.FromMilliseconds(500));
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await session.CheckStepAsync(attempt, 2, default));
        Assert.Null(await Read(session, attempt));
        Assert.Equal(new string?[] { "completed", null, null }, (await pending)!.ToArray());
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(AgentTaskStatus.Blocked, 1)]
    [InlineData(AgentTaskStatus.Failed, 1)]
    [InlineData(AgentTaskStatus.Cancelled, 1)]
    [InlineData(null, 1)]
    [InlineData(AgentTaskStatus.Completed, null)]
    [InlineData(AgentTaskStatus.Waiting, null)]
    [InlineData(AgentTaskStatus.Running, null)]
    public async Task Selection_uses_the_first_problem_in_the_recorded_summary_without_reading_or_sending(
        string? middleStatus, int? expected)
    {
        var peer = Peer();
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        int reads = 0, sends = 0;
        var states = new[] { AgentTaskStatus.Completed, middleStatus, AgentTaskStatus.Running };
        var session = new WorkflowQueueSession(peer, () => peer,
            (_, _, _, _) => { sends++; return Task.FromResult<WorkflowQueueSession.Receipt?>(receipt); },
            (_, id, _) =>
            {
                reads++;
                int index = receipt.CreatedTaskIds!.IndexOf(id);
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, states[index]!));
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        var review = await Read(session, attempt);
        Assert.NotNull(review);

        var choose = typeof(WorkflowQueueSession).GetMethod("ReviewIssueOrdinals", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(choose);
        Assert.Equal(expected is int index ? new[] { index } : Array.Empty<int>(),
            Assert.IsAssignableFrom<IReadOnlyList<int>>(choose.Invoke(null, [review])));
        Assert.Equal(middleStatus is null ? 2 : 3, reads);
        Assert.Equal(1, sends);

        // A later explicit status check still targets the originally confirmed
        // task for the selected ordinal, not the most recently created task.
        if (expected is { } selected)
        {
            int before = reads;
            Assert.Equal(middleStatus, await session.CheckStepAsync(attempt, selected, default));
            Assert.Equal(before + 1, reads);
            Assert.Equal(1, sends);
        }
    }

    [Fact]
    public async Task Run_review_keeps_each_observed_issue_and_only_the_first_unconfirmed_step()
    {
        var peer = Peer();
        var attempt = new WorkflowQueueAttempt(Guid.NewGuid().ToString("N"), "fixture input", 6);
        var receipt = new WorkflowQueueSession.Receipt(attempt.Nonce, attempt.WorkflowId,
            Enumerable.Range(1, 6).Select(_ => Guid.NewGuid().ToString("N")).ToList());
        string?[] states = [AgentTaskStatus.Blocked, AgentTaskStatus.Queued, AgentTaskStatus.Cancelled,
            AgentTaskStatus.Failed, null, null];
        int observations = 0;
        var session = new WorkflowQueueSession(peer, () => peer,
            (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(receipt),
            (_, id, _) => Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, states[observations++]!)));
        Assert.True(await session.SendAsync(attempt, false, default));
        var review = await Read(session, attempt);
        Assert.NotNull(review);

        var choose = typeof(WorkflowQueueSession).GetMethod("ReviewIssueOrdinals", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(choose);
        Assert.Equal(new[] { 0, 2, 3, 4 },
            Assert.IsAssignableFrom<IReadOnlyList<int>>(choose.Invoke(null, [review])));
        Assert.Equal(5, observations);
    }

    [Fact]
    public void Selection_action_requires_the_current_review_and_never_reads_or_resubmits()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        const string method = "private async Task RunAsync(WorkflowDto workflow, RetainedRunReview? reopened)";
        int start = source.IndexOf(method, StringComparison.Ordinal);
        int end = source.IndexOf("private async Task DeleteLeafAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string view = source[start..end];
        string marker = "selectNeedsReview.Click +=";
        Assert.DoesNotContain(marker, source[..start]);
        Assert.DoesNotContain("SetReviewOrdinal", source[..start]);
        Assert.Contains("void SetReviewOrdinals(IReadOnlyList<int> indices)", view);
        Assert.Contains(marker, view);
        string action = view.Split(marker)[1].Split("checkRun.Click +=")[0];
        Assert.Contains("!OwnsReview() || !confirmed || checkingStep || submitted is null", action);
        Assert.Contains("stepToCheck.SelectedIndex = index;", action);
        Assert.Contains("checkStep.Focus(FocusState.Programmatic);", action);
        Assert.Contains("reviewIssueIndex = (reviewIssueIndex + 1) % reviewOrdinals.Count;", action);
        Assert.Contains("reviewIssueIndex = 0;", view);
        Assert.DoesNotContain("CheckStepAsync(", action);
        Assert.DoesNotContain("SendAsync(", action);
        Assert.Contains("SetReviewOrdinals(WorkflowQueueSession.ReviewIssueOrdinals(states));", view);
        Assert.Contains("SetReviewOrdinals(Array.Empty<int>());\n                lifetime.Cancel();", view);
    }

    [Fact]
    public void The_existing_run_review_exposes_the_summary_only_after_exact_receipt_and_retires_it()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        string view = source.Split("private async Task RunAsync(WorkflowDto workflow)")[1]
            .Split("private async Task DeleteLeafAsync")[0];
        Assert.Contains("checkRun.Click +=", view);
        string check = view.Split("checkRun.Click +=")[1].Split("async Task SendAsync")[0];
        Assert.Contains("!OwnsReview() || !confirmed || checkingStep || session is null || submitted is null", check);
        Assert.Contains("await session.CheckRunAsync(submitted, reviewToken);\n                    if (!OwnsReview()) return;", check);
        Assert.Contains("not at one instant", view);
        Assert.Contains("firstUnconfirmed >= 0 ? T(\"Not reached\"", view);
        Assert.Contains("if (firstUnconfirmed < 0 && status is null) firstUnconfirmed = index;", view);
        Assert.Contains("recordedRunStates = null;", check);
        Assert.Contains("recordedRunStates = states;", check);
        Assert.DoesNotContain("SendAsync(", check);
        Assert.Contains("recordedStepStatus.Text = recordedRunStatus.Text = string.Empty;", view);
        Assert.Contains("reviewHidden = true;\n                RetireReview();", view);
    }

    [Fact]
    public void Attention_filter_reads_only_the_current_recorded_check()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("void RenderRunCheck()", StringComparison.Ordinal);
        int end = view.IndexOf("checkRun.Click +=", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string render = view[begin..end];
        Assert.Contains("!OwnsReview() || !confirmed || recordedRunStates", render);
        Assert.Contains("!onlyIssues || reviewOrdinals.Contains(index)", render);
        Assert.Contains("Steps not reached: {notReached}", render);
        Assert.Contains("issueFilter.Checked += (_, _) => RenderRunCheck();", render);
        Assert.Contains("issueFilter.Unchecked += (_, _) => RenderRunCheck();", render);
        Assert.DoesNotContain("await ", render);
        Assert.DoesNotContain("CheckRunAsync", render);
        Assert.DoesNotContain("SendAsync", render);
    }

}
