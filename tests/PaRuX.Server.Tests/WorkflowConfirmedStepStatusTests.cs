using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowConfirmedStepStatusTests
{
    private static WorkflowQueueIdentity Peer() =>
        new(new Uri("http://127.0.0.1:12345"), "fixture-owner", 123, 20, 21, "fixture-image", "fixture-bootstrap");
    private static WorkflowQueueAttempt Attempt() => new(Guid.NewGuid().ToString("N"), "fixture input", 2);
    private static WorkflowQueueSession.Receipt Receipt(WorkflowQueueAttempt attempt) => new(attempt.Nonce, attempt.WorkflowId,
        [Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")]);

    [Fact]
    public async Task No_status_request_is_sent_without_an_exact_confirmed_receipt()
    {
        var peer = Peer();
        var attempt = Attempt();
        var session = new WorkflowQueueSession(peer, () => peer, (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(null),
            (_, _, _) => throw new Xunit.Sdk.XunitException("Unconfirmed receipt sent a task status request"));
        Assert.Null(await session.CheckStepAsync(attempt, 0, default));
        Assert.False(await session.SendAsync(attempt, false, default));
        Assert.Null(await session.CheckStepAsync(attempt, 0, default));
    }

    [Fact]
    public async Task The_ordered_task_ids_are_frozen_and_only_the_selected_step_is_read()
    {
        var peer = Peer();
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        string second = receipt.CreatedTaskIds![1];
        var calls = new List<string>();
        var session = new WorkflowQueueSession(peer, () => peer,
            (_, _, check, _) => check ? throw new Xunit.Sdk.XunitException("Confirmed receipt was reread")
                : Task.FromResult<WorkflowQueueSession.Receipt?>(receipt),
            (identity, id, _) =>
            {
                Assert.Equal(peer, identity);
                calls.Add(id);
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, "running"));
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        receipt.CreatedTaskIds[1] = Guid.NewGuid().ToString("N");
        Assert.False(await session.SendAsync(attempt, true, default));
        Assert.Null(await session.CheckStepAsync(Attempt(), 1, default));
        Assert.Null(await session.CheckStepAsync(attempt, -1, default));
        Assert.Null(await session.CheckStepAsync(attempt, 2, default));
        Assert.Equal("running", await session.CheckStepAsync(attempt, 1, default));
        Assert.Equal(second, Assert.Single(calls));
    }

    [Fact]
    public async Task A_foreign_id_or_unknown_status_never_certifies_a_selected_step()
    {
        var peer = Peer();
        var attempt = Attempt();
        var receipt = Receipt(attempt);
        int reads = 0;
        var session = new WorkflowQueueSession(peer, () => peer, (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(receipt),
            (_, id, _) => Task.FromResult<WorkflowQueueSession.StepStatus?>(++reads == 1
                ? new(receipt.CreatedTaskIds![0], "completed") : new(id, "not-a-wire-status")));
        Assert.True(await session.SendAsync(attempt, false, default));
        Assert.Null(await session.CheckStepAsync(attempt, 1, default));
        Assert.Null(await session.CheckStepAsync(attempt, 1, default));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task A_replacement_Core_is_refused_before_or_after_the_explicit_get()
    {
        var peer = Peer();
        var replacement = peer with { ProcessId = 777 };
        WorkflowQueueIdentity current = peer;
        var attempt = Attempt();
        int reads = 0;
        var session = new WorkflowQueueSession(peer, () => current, (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(Receipt(attempt)),
            (_, id, _) => {
                reads++;
                current = replacement;
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(new(id, "completed"));
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        current = replacement;
        Assert.Null(await session.CheckStepAsync(attempt, 0, default));
        Assert.Equal(0, reads);
        current = peer;
        Assert.Null(await session.CheckStepAsync(attempt, 0, default));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Closing_or_overlapping_a_check_cannot_accept_or_send_a_late_status()
    {
        var peer = Peer();
        var attempt = Attempt();
        var pending = new TaskCompletionSource<WorkflowQueueSession.StepStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        string? observedId = null;
        int reads = 0;
        var session = new WorkflowQueueSession(peer, () => peer, (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(Receipt(attempt)),
            (_, id, token) => {
                reads++;
                observedId = id;
                Assert.Equal(lifetime.Token, token);
                return pending.Task;
            });
        Assert.True(await session.SendAsync(attempt, false, default));
        var read = session.CheckStepAsync(attempt, 1, lifetime.Token);
        Assert.Null(await session.CheckStepAsync(attempt, 0, lifetime.Token));
        lifetime.Cancel();
        pending.SetResult(new(observedId, "completed"));
        Assert.Null(await read);
        Assert.Null(await session.CheckStepAsync(attempt, 1, lifetime.Token));
        Assert.Equal(1, reads);
    }
}
