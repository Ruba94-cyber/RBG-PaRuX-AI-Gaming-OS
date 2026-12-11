using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PreparedEvidenceReadLifetimeTests
{
    [Fact]
    public async Task Explicit_stop_cancels_only_the_exact_transport_and_drops_a_late_reply()
    {
        using var view = new CancellationTokenSource();
        using var exact = new PreparedEvidenceReadLifetime(view.Token, Timeout.InfiniteTimeSpan);
        using var other = new PreparedEvidenceReadLifetime(view.Token, Timeout.InfiniteTimeSpan);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> read = CandidateUtilityReadFence.ReadAsync(
            ct =>
            {
                Assert.Equal(exact.Token, ct);
                return pending.Task;
            }, exact.Token, () => true);
        Assert.False(exact.TryStopFromOwner(ownsCurrentRead: false));
        Assert.False(exact.Token.IsCancellationRequested);
        Assert.True(exact.TryStopFromOwner(ownsCurrentRead: true));
        Assert.True(exact.OwnerStopRequested);
        Assert.True(exact.Token.IsCancellationRequested);
        Assert.False(exact.TryStopFromOwner(ownsCurrentRead: true));
        Assert.False(other.Token.IsCancellationRequested);
        Assert.False(view.IsCancellationRequested);
        pending.SetResult("late result after cancellation");
        Assert.Null(await read);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Automatic_retirement_cannot_be_claimed_as_an_owner_stop(bool cancelOriginalView)
    {
        using var view = new CancellationTokenSource();
        using var reader = new PreparedEvidenceReadLifetime(view.Token, Timeout.InfiniteTimeSpan);
        if (cancelOriginalView) view.Cancel();
        else reader.Retire();

        Assert.True(reader.Token.IsCancellationRequested);
        Assert.False(reader.TryStopFromOwner(ownsCurrentRead: true));
        Assert.False(reader.OwnerStopRequested);
    }
}
