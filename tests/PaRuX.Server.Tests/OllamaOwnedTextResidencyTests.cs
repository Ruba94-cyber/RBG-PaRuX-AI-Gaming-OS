using System.Collections.Immutable;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaOwnedTextResidencyTests
{
    [Theory]
    [InlineData("awake", true, 1)]
    [InlineData("asleep", false, 1)]
    [InlineData("absent", false, 0)]
    [InlineData("hot-pool-no-single-descriptor", false, 0)]
    [InlineData("missing-marker", false, 0)]
    [InlineData("foreign-marker", false, 0)]
    [InlineData("foreign-listener", false, 0)]
    [InlineData("launch-replaced-after-awake", false, 1)]
    [InlineData("listener-replaced-after-awake", false, 1)]
    [InlineData("marker-replaced-after-awake", false, 1)]
    public async Task Ps_reports_only_the_same_observed_owned_awake_single_model(string scenario, bool expected, int reads)
    {
        string path = Path.GetFullPath("fixture.gguf");
        var descriptor = new TextLaunchDescriptor(1, "cuda", ImmutableArray<string>.Empty,
            ImmutableArray<string>.Empty, "fixture", path);
        TextLaunchBinding? launch = scenario == "absent" ? null : new(
            new ExpectedPeerIdentity(42, 7, "fixture"),
            scenario == "hot-pool-no-single-descriptor" ? null : descriptor);
        TextLaunchBinding? first = launch;
        bool owned = scenario != "foreign-listener";
        string marker = scenario == "missing-marker" ? ""
            : scenario == "foreign-marker" ? Path.GetFullPath("another.gguf") : path;
        int observations = 0;
        string? resident = await OllamaOwnedTextResidency.ReadObservedAsync(
            () => launch, () => 6189, () => marker, (_, _) => owned,
            (observed, port, model, _) =>
            {
                Assert.Same(first, observed);
                Assert.Equal(6189, port);
                Assert.Equal(path, model);
                observations++;
                if (scenario == "launch-replaced-after-awake")
                    launch = new(new ExpectedPeerIdentity(42, 7, "fixture"), descriptor);
                if (scenario == "listener-replaced-after-awake") owned = false;
                if (scenario == "marker-replaced-after-awake") marker = Path.GetFullPath("another.gguf");
                return Task.FromResult(scenario != "asleep");
            }, CancellationToken.None);

        Assert.Equal(expected ? path : null, resident);
        Assert.Equal(reads, observations);
    }

    [Theory]
    [InlineData("""{"is_sleeping":false}""", true)]
    [InlineData("""{"is_sleeping":true}""", false)]
    [InlineData("""{"is_sleeping":"false"}""", false)]
    [InlineData("""{"is_sleeping":null}""", false)]
    [InlineData("""{"is_sleeping":false,"is_sleeping":false}""", false)]
    [InlineData("""{"is_sleeping":false,"model_path":"different.gguf"}""", false)]
    [InlineData("""{"is_sleeping":false,"model_path":null}""", false)]
    [InlineData("""{"total_slots":1}""", false)]
    [InlineData("[]", false)]
    public async Task Props_requires_explicit_boolean_awake_and_no_contradictory_model(string json, bool expected)
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(json));
        Assert.Equal(expected, await OllamaOwnedTextResidency.ReadAwakePropsAsync(content,
            Path.GetFullPath("fixture.gguf"), CancellationToken.None));
    }

    [Fact]
    public async Task A_matching_model_in_awake_props_is_admitted_and_an_oversized_body_is_not()
    {
        string path = Path.GetFullPath("fixture.gguf");
        using var good = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { is_sleeping = false, model_path = path }));
        Assert.True(await OllamaOwnedTextResidency.ReadAwakePropsAsync(good, path, CancellationToken.None));

        using var oversized = new MemoryStream(Encoding.UTF8.GetBytes("""{"is_sleeping":false,"padding":""" + '"'
            + new string('x', OllamaOwnedTextResidency.MaximumPropsBytes) + "\"}"));
        Assert.False(await OllamaOwnedTextResidency.ReadAwakePropsAsync(oversized, path, CancellationToken.None));
    }
    [Theory]
    [InlineData("timely", true, 1)]
    [InlineData("expired-before-read", false, 0)]
    [InlineData("expired-during-read", false, 1)]
    public async Task Only_a_timely_status_result_can_attest_residency(string scenario, bool expected, int expectedReads)
    {
        using var caller = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
        if (scenario == "expired-before-read") timeout.Cancel();
        int reads = 0;
        bool result = await OllamaOwnedTextResidency.ReadWithinStatusDeadlineAsync(
            async token =>
            {
                Assert.Equal(deadline.Token, token);
                reads++;
                await Task.Yield();
                if (scenario == "expired-during-read") timeout.Cancel();
                return true; // An observation that ignored cancellation.
            }, false, caller.Token, deadline.Token);
        Assert.Equal(expected, result);
        Assert.Equal(expectedReads, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_caller_cancellation_is_propagated_even_when_the_reader_reports_success(bool timeoutAlso)
    {
        using var caller = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            OllamaOwnedTextResidency.ReadWithinStatusDeadlineAsync(
                async _ =>
                {
                    await Task.Yield();
                    if (timeoutAlso) timeout.Cancel();
                    caller.Cancel();
                    return true;
                }, false, caller.Token, deadline.Token));
        Assert.Equal(caller.Token, failure.CancellationToken);
    }
}
