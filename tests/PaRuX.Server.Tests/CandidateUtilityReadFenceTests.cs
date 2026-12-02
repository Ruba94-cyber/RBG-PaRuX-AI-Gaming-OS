using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateUtilityReadFenceTests
{
    [Fact]
    public async Task Obsolete_read_can_neither_publish_late_value_nor_start_followup()
    {
        using var original = new CancellationTokenSource();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ownsView = true;
        var first = CandidateUtilityReadFence.ReadAsync(ct =>
        {
            Assert.Equal(original.Token, ct);
            return pending.Task;
        }, original.Token, () => ownsView);
        ownsView = false;
        pending.SetResult("obsolete");
        Assert.Null(await first);
        Assert.Null(await CandidateUtilityReadFence.ReadAsync<string>(
            _ => throw new InvalidOperationException("Stale followup should not start."), original.Token, () => ownsView));
    }

    [Fact]
    public async Task Current_followup_uses_original_token_and_late_cancellation_suppresses_result()
    {
        using var original = new CancellationTokenSource();
        Assert.Equal("comparison", await CandidateUtilityReadFence.ReadAsync(ct =>
        {
            Assert.Equal(original.Token, ct);
            return Task.FromResult("comparison");
        }, original.Token, () => true));
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var followup = CandidateUtilityReadFence.ReadAsync(ct =>
        {
            Assert.Equal(original.Token, ct);
            return pending.Task;
        }, original.Token, () => true);
        original.Cancel();
        pending.SetResult("old scope");
        Assert.Null(await followup);
    }
}
