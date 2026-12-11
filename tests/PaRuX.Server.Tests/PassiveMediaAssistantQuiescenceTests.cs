using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PassiveMediaAssistantQuiescenceTests
{
    [Theory]
    [InlineData("TextServerAbsent", false)]
    [InlineData("Unsupported", false)]
    [InlineData("Unsupported", true)]
    [InlineData("Malformed", true)]
    public async Task Passive_admission_never_substitutes_fallback_for_positive_idle(string state, bool responded)
    {
        int fallbackCalls = 0;
        var probe = new TextInferenceQuiescence.SlotProbe(
            Enum.Parse<TextInferenceQuiescence.SlotState>(state), 0, 0, responded);
        await Assert.ThrowsAsync<TextRuntimeStateUnavailableException>(() =>
            TextInferenceQuiescence.WaitForObservedIdleAsync(TimeSpan.FromSeconds(2),
                _ => Task.FromResult(probe), _ => { fallbackCalls++; return Task.FromResult(false); },
                () => false, default, requirePositiveIdle: true));
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task Cold_explicit_swap_still_accepts_no_listener_and_an_unsupported_responder()
    {
        int fallbackCalls = 0;
        Task With(TextInferenceQuiescence.SlotState state) =>
            TextInferenceQuiescence.WaitForObservedIdleAsync(TimeSpan.FromSeconds(2),
                _ => Task.FromResult(new TextInferenceQuiescence.SlotProbe(state, 0, 0, true)),
                _ => { fallbackCalls++; return Task.FromResult(false); }, () => false, default);

        await With(TextInferenceQuiescence.SlotState.TextServerAbsent);
        await With(TextInferenceQuiescence.SlotState.Unsupported);
        Assert.Equal(1, fallbackCalls);
    }

    [Fact]
    public async Task Passive_admission_waits_for_observed_slots_and_the_last_core_reader()
    {
        int reads = 0;
        await TextInferenceQuiescence.WaitForObservedIdleAsync(TimeSpan.FromSeconds(2),
            _ =>
            {
                reads++;
                return Task.FromResult(new TextInferenceQuiescence.SlotProbe(
                    reads == 1 ? TextInferenceQuiescence.SlotState.Busy : TextInferenceQuiescence.SlotState.Idle,
                    1, reads == 1 ? 1 : 0));
            },
            _ => throw new InvalidOperationException("Fallback is not a passive observation."),
            () => reads == 2, default, requirePositiveIdle: true);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task Cancellation_while_sampling_idle_does_not_confirm_release()
    {
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TextInferenceQuiescence.WaitForObservedIdleAsync(TimeSpan.FromSeconds(2),
                _ =>
                {
                    cts.Cancel();
                    return Task.FromResult(new TextInferenceQuiescence.SlotProbe(TextInferenceQuiescence.SlotState.Idle, 1, 0));
                }, _ => throw new InvalidOperationException(), () => false, cts.Token, requirePositiveIdle: true));
    }
}
