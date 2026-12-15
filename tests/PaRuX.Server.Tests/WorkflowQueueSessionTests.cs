using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowQueueSessionTests
{
    private static WorkflowQueueIdentity Identity() =>
        new(new Uri("http://127.0.0.1:12345"), "inert-fixture", 123, 10, 11, "fixture-image", "fixture-bootstrap");

    private static WorkflowQueueAttempt Attempt() => new(Guid.NewGuid().ToString("N"), "operator input", 2);

    private static WorkflowQueueSession.Receipt Receipt(WorkflowQueueAttempt attempt) =>
        new(attempt.Nonce, attempt.WorkflowId, [Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")]);

    [Fact]
    public async Task Missing_confirmation_only_allows_an_explicit_read_for_the_original_attempt()
    {
        var original = Identity();
        var attempt = Attempt();
        var actions = new List<bool>();
        var session = new WorkflowQueueSession(original, () => original, (peer, submitted, check, _) =>
        {
            Assert.Equal(original, peer);
            Assert.Same(attempt, submitted);
            actions.Add(check);
            return Task.FromResult(check ? Receipt(submitted) : null);
        });
        Assert.False(await session.SendAsync(attempt, true, default));
        Assert.False(await session.SendAsync(attempt, false, default));
        Assert.False(await session.SendAsync(attempt, false, default));
        Assert.False(await session.SendAsync(Attempt(), true, default));
        Assert.Equal(new[] { false }, actions);
        Assert.True(await session.SendAsync(attempt, true, default));
        Assert.Equal(new[] { false, true }, actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_waits_for_the_original_or_other_check_to_settle(bool checking)
    {
        var original = Identity();
        var attempt = Attempt();
        var pending = new TaskCompletionSource<WorkflowQueueSession.Receipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var session = new WorkflowQueueSession(original, () => original, (_, submitted, check, _) =>
        {
            Assert.Same(attempt, submitted);
            calls++;
            if (check == checking && calls == (checking ? 2 : 1)) return pending.Task;
            return Task.FromResult(check ? Receipt(submitted) : null);
        });
        if (checking) Assert.False(await session.SendAsync(attempt, false, default));
        Task<bool> waiting = session.SendAsync(attempt, checking, default);
        Assert.False(waiting.IsCompleted);
        Assert.False(await session.SendAsync(attempt, true, default));
        Assert.False(await session.SendAsync(attempt, false, default));
        Assert.Equal(checking ? 2 : 1, calls);
        pending.SetResult(null);
        Assert.False(await waiting);
        Assert.True(await session.SendAsync(attempt, true, default));
        Assert.Equal(checking ? 3 : 2, calls);
    }

    private static bool ConfirmedReceipt(WorkflowQueueSession session, WorkflowQueueAttempt attempt)
    {
        var inspect = typeof(WorkflowQueueSession).GetMethod("HasConfirmedReceipt",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(inspect);
        return (bool)inspect.Invoke(session, [attempt])!;
    }

    [Fact]
    public async Task Reopened_review_recovers_the_same_nonce_without_a_second_submission()
    {
        var original = Identity();
        var attempt = Attempt();
        var exact = Receipt(attempt);
        var actions = new List<bool>();
        using var closedReview = new CancellationTokenSource();
        var session = new WorkflowQueueSession(original, () => original, (_, submitted, check, _) =>
        {
            Assert.Same(attempt, submitted);
            Assert.Equal(attempt.Nonce, submitted.Nonce);
            actions.Add(check);
            if (!check) closedReview.Cancel(); // Core accepted while the first view closed.
            return Task.FromResult<WorkflowQueueSession.Receipt?>(exact);
        });
        Assert.False(await session.SendAsync(attempt, false, closedReview.Token));
        Assert.False(ConfirmedReceipt(session, attempt));
        Assert.True(await session.SendAsync(attempt, true, default));
        Assert.True(ConfirmedReceipt(session, attempt));
        Assert.False(ConfirmedReceipt(session, Attempt()));
        Assert.False(await session.SendAsync(attempt, false, default));
        Assert.Equal(new[] { false, true }, actions);
    }

    [Fact]
    public async Task Reopened_confirmation_is_historical_and_never_grants_reads_from_a_replacement_core()
    {
        var original = Identity();
        var current = original;
        var attempt = Attempt();
        int reads = 0;
        var session = new WorkflowQueueSession(original, () => current,
            (_, submitted, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(Receipt(submitted)),
            (_, _, _) => { reads++; return Task.FromResult<WorkflowQueueSession.StepStatus?>(null); });
        Assert.True(await session.SendAsync(attempt, false, default));
        current = original with { ProcessStartUtcTicks = original.ProcessStartUtcTicks + 1 };
        Assert.True(ConfirmedReceipt(session, attempt));
        Assert.Null(await session.CheckRunAsync(attempt, default));
        Assert.Null(await session.CheckStepAsync(attempt, 0, default));
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Passive_check_refuses_replacement_identity_without_dispatch()
    {
        var original = Identity();
        WorkflowQueueIdentity? current = original;
        int calls = 0;
        var session = new WorkflowQueueSession(original, () => current, (_, _, _, _) =>
        {
            calls++;
            return Task.FromResult<WorkflowQueueSession.Receipt?>(null);
        });
        var attempt = Attempt();
        Assert.False(await session.SendAsync(attempt, false, default));
        foreach (var replacement in new WorkflowQueueIdentity?[]
        {
            null, original with { OwnerToken = "other-fixture" }, original with { ProcessId = 124 },
            original with { ProcessStartUtcTicks = 12 }, original with { BootstrapUtcTicks = 12 },
            original with { ImagePath = "other-image" }, original with { BootstrapPath = "other-bootstrap" },
            original with { Endpoint = new Uri("http://127.0.0.1:12346") },
        })
        {
            current = replacement;
            Assert.False(await session.SendAsync(attempt, true, default));
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Receipt_is_rejected_if_core_changes_during_read()
    {
        var original = Identity();
        var current = original;
        var session = new WorkflowQueueSession(original, () => current, (_, submitted, check, _) =>
        {
            if (!check) return Task.FromResult<WorkflowQueueSession.Receipt?>(null);
            current = original with { OwnerToken = "other-fixture" };
            return Task.FromResult<WorkflowQueueSession.Receipt?>(Receipt(submitted));
        });
        var attempt = Attempt();
        Assert.False(await session.SendAsync(attempt, false, default));
        Assert.False(await session.SendAsync(attempt, true, default));
    }

    [Fact]
    public async Task Closed_review_suppresses_late_receipt_even_if_transport_returns_success()
    {
        var original = Identity();
        var pending = new TaskCompletionSource<WorkflowQueueSession.Receipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = Attempt();
        using var lifetime = new CancellationTokenSource();
        int calls = 0;
        var session = new WorkflowQueueSession(original, () => original, (_, _, _, token) =>
        {
            Assert.Equal(lifetime.Token, token);
            calls++;
            return pending.Task;
        });
        Task<bool> waiting = session.SendAsync(attempt, false, lifetime.Token);
        lifetime.Cancel();
        pending.SetResult(Receipt(attempt));
        Assert.False(await waiting);
        Assert.False(await session.SendAsync(attempt, true, lifetime.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Nonce_revision_and_ordered_distinct_ids_must_belong_to_submitted_review()
    {
        var original = Identity();
        var attempt = Attempt();
        var expected = Receipt(attempt);
        var invalid = new WorkflowQueueSession.Receipt?[]
        {
            null, expected with { WorkflowId = Guid.NewGuid().ToString("N") },
            expected with { Nonce = Guid.NewGuid().ToString("N") },
            expected with { CreatedTaskIds = ["bad", "bad"] },
            expected with { CreatedTaskIds = [expected.CreatedTaskIds![0]] },
            expected with { CreatedTaskIds = [expected.CreatedTaskIds![0], expected.CreatedTaskIds![0]] },
        };
        var presented = new Queue<WorkflowQueueSession.Receipt?>(invalid.Append(expected));
        var session = new WorkflowQueueSession(original, () => original,
            (_, _, _, _) => Task.FromResult(presented.Dequeue()));
        Assert.False(await session.SendAsync(attempt, false, default));
        for (int i = 1; i < invalid.Length; i++)
            Assert.False(await session.SendAsync(attempt, true, default));
        Assert.True(await session.SendAsync(attempt, true, default));
    }
}
