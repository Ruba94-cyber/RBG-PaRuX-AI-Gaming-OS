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
    [InlineData("busy", "DeferredBusy", 2)]
    [InlineData("ambiguous", "Unconfirmed", 2)]
    [InlineData("unavailable", "Unconfirmed", 2)]
    [InlineData("ownership-changed", "Unconfirmed", 1)]
    [InlineData("reader-arrived", "Unconfirmed", 2)]
    [InlineData("idle", "Exited", 2)]
    [InlineData("sleep-wakes-busy", "DeferredBusy", 2)]
    [InlineData("busy-first", "DeferredBusy", 1)]
    public async Task PassiveAssistantRetirementConfirmsQuietAgainWithoutSubstitutingUnknownEvidence(
        string scenario, string expected, int expectedObservations)
    {
        int observations = 0, slotsReads = 0, stops = 0;
        bool current = true, coreReader = false;
        Task<HttpResponseMessage> ReadAsync(string path, CancellationToken _)
        {
            if (path == "/props")
            {
                observations++;
                bool asleep = scenario == "sleep-wakes-busy" && observations == 1;
                return Reply(asleep ? """{"is_sleeping":true}""" : """{"is_sleeping":false}""");
            }
            Assert.Equal("/slots", path);
            slotsReads++;
            if (observations == 1 && scenario == "ownership-changed") current = false;
            if (observations == 2 && scenario == "reader-arrived") coreReader = true;
            if (observations == 2 && scenario == "unavailable")
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            return Reply((observations, scenario) switch
            {
                (1, "busy-first") or (2, "busy" or "sleep-wakes-busy") => """[{"id":0,"is_processing":true}]""",
                (2, "ambiguous") => """[{"id":0,"is_processing":false,"IS_PROCESSING":true}]""",
                _ => """[{"id":0,"is_processing":false}]"""
            });
        }
        static Task<HttpResponseMessage> Reply(string body) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });

        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => current,
            ct => TextInferenceQuiescence.ConfirmPassiveAssistantIdleAsync(1, 1, ReadAsync, () => current, () => coreReader, ct),
            canCommit => { Assert.True(canCommit()); stops++; return true; }, default, default);
        Assert.Equal(expected, result.ToString());
        Assert.Equal(expectedObservations, observations);
        Assert.Equal(scenario == "sleep-wakes-busy" ? expectedObservations - 1 : expectedObservations, slotsReads);
        Assert.Equal(expected == "Exited" ? 1 : 0, stops);
    }

    [Theory]
    [InlineData("1", null, null, 1)]
    [InlineData("2", "LLAMA_ARG_N_PARALLEL", "2", 2)]
    [InlineData("2", "LLAMA_ARG_N_PARALLEL", "1", null)]
    [InlineData("2", "LLAMA_ARG_PARALLEL", "1", null)]
    [InlineData("2", "LLAMA_ARG_N_PARALLEL", "auto", null)]
    [InlineData("0", null, null, null)]
    [InlineData("-1", null, null, null)]
    [InlineData(null, "LLAMA_ARG_N_PARALLEL", "1", null)]
    public void Expected_passive_slot_count_comes_only_from_a_consistent_exact_launch(
        string? parallel, string? variable, string? value, int? expected)
    {
        var argv = new List<string> { "--model", "fixture.gguf", "--host", "127.0.0.1" };
        if (parallel is not null) argv.AddRange(["--parallel", parallel]);
        var env = new Dictionary<string, string>();
        if (variable is not null) env.Add(variable, value!);
        var descriptor = Assert.IsType<TextLaunchDescriptor>(TextLaunchDescriptor.Create("text-cuda", argv, env).Descriptor);
        Assert.Equal(expected, descriptor.ReadExplicitParallelSlots());
    }

    [Theory]
    [InlineData(2, """[{"id":0,"is_processing":false}]""", false, "Unconfirmed", 2)]
    [InlineData(1, """[{"id":1,"is_processing":false}]""", false, "Unconfirmed", 2)]
    [InlineData(2, """[{"id":0,"is_processing":false},{"id":2,"is_processing":false}]""", false, "Unconfirmed", 2)]
    [InlineData(2, """[{"id":0,"is_processing":true}]""", false, "Unconfirmed", 2)]
    [InlineData(2, """[{"id":1,"is_processing":false},{"id":0,"is_processing":false}]""", false, "Exited", 4)]
    [InlineData(2, """[{"id":1,"is_processing":true},{"id":0,"is_processing":false}]""", false, "DeferredBusy", 2)]
    [InlineData(null, """[{"id":0,"is_processing":false}]""", false, "Unconfirmed", 1)]
    [InlineData(null, "not read", true, "Exited", 2)]
    public async Task Passive_slot_retirement_requires_complete_positive_coverage_of_the_exact_awake_launch(
        int? expectedSlots, string body, bool sleeping, string expected, int expectedRequests)
    {
        int calls = 0, stops = 0;
        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => true,
            ct => TextInferenceQuiescence.ConfirmPassiveAssistantIdleAsync(1, expectedSlots, (path, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(path == "/props"
                        ? sleeping ? """{"is_sleeping":true}""" : """{"is_sleeping":false}"""
                        : body)
                });
            }, () => true, () => false, ct),
            canCommit => { Assert.True(canCommit()); stops++; return true; }, default, default);
        Assert.Equal(expected, result.ToString());
        Assert.Equal(expectedRequests, calls);
        Assert.Equal(expected == "Exited" ? 1 : 0, stops);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task PassiveAssistantRetirementCannotSpendAnotherBudgetOnTheSecondObservation(
        bool cancelDuringSecondRead, int expectedRequests)
    {
        using var budget = new CancellationTokenSource();
        int reads = 0, stops = 0;
        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => true,
            ct => TextInferenceQuiescence.ConfirmPassiveAssistantIdleAsync(1, 1, (path, token) =>
            {
                reads++;
                if (cancelDuringSecondRead && reads == 3) budget.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(path == "/props" ? """{"is_sleeping":false}""" : """[{"id":0,"is_processing":false}]""")
                });
            }, () => true, () =>
            {
                if (!cancelDuringSecondRead && reads == 2) budget.Cancel();
                return false;
            }, ct), _ => { stops++; return true; }, default, budget.Token);
        Assert.Equal(PassiveMediaAssistantRelease.StopOutcome.Unconfirmed, result);
        Assert.Equal(expectedRequests, reads);
        Assert.Equal(0, stops);
    }

    [Theory]
    [InlineData("/props", true, false, false, "Unconfirmed")]
    [InlineData("/props", false, false, false, "Unconfirmed")]
    [InlineData("/slots", false, false, false, "Unconfirmed")]
    [InlineData("/slots", false, true, false, "Unconfirmed")]
    [InlineData("/props", true, false, true, "Unconfirmed")]
    [InlineData("/props", false, false, true, "Exited")]
    public async Task Passive_admission_requires_a_complete_bounded_observation_body(
        string target, bool hasContentLength, bool busy, bool exactLimit, string expected)
    {
        const int limit = 512 * 1024;
        string positive = target == "/props" ? """{"is_sleeping":true}""" : busy
            ? """[{"id":0,"is_processing":true}]""" : """[{"id":0,"is_processing":false}]""";
        byte[] response = System.Text.Encoding.UTF8.GetBytes(positive.PadRight(
            exactLimit ? limit : limit + 9_000, ' '));
        int calls = 0, stops = 0;
        var reads = new List<ObservedStream>();
        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => true,
            token => TextInferenceQuiescence.ConfirmPassiveAssistantIdleAsync(1, 1, (path, _) =>
            {
                calls++;
                if (path != target)
                    return Reply(new StringContent("""{"is_sleeping":false}"""));
                var stream = new ObservedStream(response);
                reads.Add(stream);
                var content = new StreamContent(stream);
                if (hasContentLength)
                    content.Headers.ContentLength = exactLimit ? limit + 1 : response.LongLength;
                return Reply(content);
            }, () => true, () => false, token), _ => { stops++; return true; }, default, default);
        Assert.Equal(expected, result.ToString());
        Assert.Equal(expected == "Exited" ? 1 : 0, stops);
        Assert.Equal(target == "/slots" || expected == "Exited" ? 2 : 1, calls);
        Assert.All(reads, read => Assert.Equal(hasContentLength ? 0 : exactLimit ? limit : limit + 1, read.BytesRead));

        static Task<HttpResponseMessage> Reply(HttpContent content) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Passive_admission_refuses_valid_json_with_a_contradictory_body_length(int difference)
    {
        byte[] json = """{"is_sleeping":true}"""u8.ToArray();
        int calls = 0;
        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => true,
            token => TextInferenceQuiescence.ConfirmPassiveAssistantIdleAsync(1, 1, (path, _) =>
            {
                Assert.Equal("/props", path);
                calls++;
                var content = new StreamContent(new ObservedStream(json));
                content.Headers.ContentLength = json.LongLength + difference;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
            }, () => true, () => false, token),
            _ => throw new InvalidOperationException("The response did not establish idleness."), default, default);
        Assert.Equal(PassiveMediaAssistantRelease.StopOutcome.Unconfirmed, result);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true, 206, false, false)]
    [InlineData(false, 206, false, true)]
    [InlineData(true, 200, true, false)]
    [InlineData(false, 200, true, true)]
    [InlineData(false, 201, false, false)]
    public async Task Passive_admission_ignores_nonwhole_success_responses(
        bool props, int status, bool hasContentRange, bool busy)
    {
        byte[] json = System.Text.Encoding.UTF8.GetBytes(props ? """{"is_sleeping":true}""" : busy
            ? """[{"id":0,"is_processing":true}]""" : """[{"id":0,"is_processing":false}]""");
        using var rejected = new ObservedStream(json);
        int calls = 0;
        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => true,
            token => TextInferenceQuiescence.ConfirmPassiveAssistantIdleAsync(1, 1, (path, _) =>
            {
                calls++;
                if (!props && path == "/props")
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        { Content = new StringContent("""{"is_sleeping":false}""") });
                Assert.Equal(props ? "/props" : "/slots", path);
                var content = new StreamContent(rejected);
                if (hasContentRange) content.Headers.TryAddWithoutValidation("Content-Range", "unparseable");
                return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status)
                    { Content = content });
            }, () => true, () => false, token),
            _ => throw new InvalidOperationException("The response did not establish idleness."), default, default);
        Assert.Equal(PassiveMediaAssistantRelease.StopOutcome.Unconfirmed, result);
        Assert.Equal(props ? 1 : 2, calls);
        Assert.Equal(0, rejected.BytesRead);
    }

    private sealed class ObservedStream(byte[] data) : Stream
    {
        private int _offset;
        public int BytesRead => _offset;
        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override int Read(Span<byte> buffer)
        {
            int read = Math.Min(buffer.Length, data.Length - _offset);
            data.AsSpan(_offset, read).CopyTo(buffer);
            _offset += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
