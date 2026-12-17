using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PassiveMediaAssistantQuiescenceTests
{
    [Theory]
    [InlineData("""{"is_sleeping":true,"other":0}""", true)]
    [InlineData("""{"is_sleeping":false}""", false)]
    [InlineData("""{"other":{"is_sleeping":true}}""", false)]
    [InlineData("[]", false)]
    public void Passive_sleep_shortcut_requires_a_single_canonical_boolean(string body, bool sleeping)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(sleeping, TextInferenceQuiescence.ReadPassiveSleepObservation(document.RootElement));
    }

    [Theory]
    [InlineData("""{"is_sleeping":false,"is_sleeping":true}""")]
    [InlineData("""{"is_sleeping":true,"is_sleeping":false}""")]
    [InlineData("""{"is_sleeping":true,"is\u005fsleeping":true}""")]
    [InlineData("""{"IS_SLEEPING":true}""")]
    [InlineData("""{"is_sleeping":null}""")]
    [InlineData("""{"is_sleeping":"true"}""")]
    public void Ambiguous_sleep_observation_cannot_certify_passive_idleness(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Throws<TextRuntimeStateUnavailableException>(() =>
            TextInferenceQuiescence.ReadPassiveSleepObservation(document.RootElement));
    }

    [Theory]
    [InlineData("""[{"id":0,"is_processing":false,"IS_PROCESSING":true}]""", "Idle", "Unconfirmed")]
    [InlineData("""[{"IS_PROCESSING":true,"id":0,"is_processing":false}]""", "Idle", "Unconfirmed")]
    [InlineData("""[{"id":0,"ID":1,"is_processing":false}]""", "Idle", "Unconfirmed")]
    [InlineData("""[{"id":0,"is_processing":true,"Is_Processing":false}]""", "Busy", "Unconfirmed")]
    [InlineData("""[{"id":0,"is_processing":false,"other":{"ID":1,"IS_PROCESSING":true}}]""", "Idle", "Exited")]
    [InlineData("""[{"id":0,"is_processing":false}]""", "Idle", "Exited")]
    [InlineData("""[{"id":0,"is_processing":true}]""", "Busy", "DeferredBusy")]
    public async Task ExactPassiveSlotReadCannotStopOrDeferFromAmbiguousConsumedFields(
        string body, string ordinaryState, string outcome)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(ordinaryState, TextInferenceQuiescence.ParseSlots(document.RootElement).State.ToString());
        int reads = 0, stops = 0;
        var actual = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => true,
            token => TextInferenceQuiescence.ObservePassiveAssistantSlotsAsync(
                probe => TextInferenceQuiescence.ProbeSlotsEndpointAsync("http://fixture.invalid/slots", 1, probe,
                    (route, _) =>
                    {
                        Assert.Equal("/slots", route);
                        reads++;
                        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        { Content = new StringContent(body) });
                    }), () => true, () => false, token),
            canCommit => { Assert.True(canCommit()); stops++; return true; }, default, default);
        Assert.Equal(outcome, actual.ToString());
        Assert.Equal(1, reads);
        Assert.Equal(outcome == "Exited" ? 1 : 0, stops);
    }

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

    [Theory]
    [InlineData("Busy", 2, 1, true, false, "Busy")]
    [InlineData("Busy", 0, 1, true, false, "Unavailable")]
    [InlineData("Busy", 2, 0, true, false, "Unavailable")]
    [InlineData("Busy", 2, 1, false, false, "Unavailable")]
    [InlineData("Malformed", 2, 1, true, false, "Unavailable")]
    [InlineData("Unsupported", 2, 1, true, true, "Unavailable")]
    [InlineData("TextServerAbsent", 0, 0, true, false, "Unavailable")]
    [InlineData("Idle", 2, 0, true, true, "Unavailable")]
    [InlineData("Idle", 2, 0, true, false, "Idle")]
    public async Task A_passive_slot_result_must_be_fresh_positive_and_owned(
        string state, int slots, int processing, bool currentAfter, bool reader, string expected)
    {
        bool current = true;
        var result = await TextInferenceQuiescence.ObservePassiveAssistantSlotsAsync(_ =>
        {
            current = currentAfter;
            return Task.FromResult(new TextInferenceQuiescence.SlotProbe(
                Enum.Parse<TextInferenceQuiescence.SlotState>(state), slots, processing));
        }, () => current, () => reader, default);
        Assert.Equal(expected, result.ToString());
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
