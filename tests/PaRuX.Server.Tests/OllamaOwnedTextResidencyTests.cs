using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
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
    [InlineData("foreign-body-model", false, 1)]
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
        var resident = await OllamaOwnedTextResidency.ReadObservedAsync(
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
                return Task.FromResult<OllamaOwnedTextResidency.Observation?>(scenario == "asleep" ? null
                    : new(scenario == "foreign-body-model" ? Path.GetFullPath("other.gguf") : model, 4096));
            }, CancellationToken.None);

        Assert.Equal(expected ? path : null, resident?.ModelPath);
        Assert.Equal(expected ? 4096 : (int?)null, resident?.ContextLength);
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
            Path.GetFullPath("fixture.gguf"), CancellationToken.None) is not null);
    }

    [Fact]
    public async Task A_matching_model_in_awake_props_is_admitted_and_an_oversized_body_is_not()
    {
        string path = Path.GetFullPath("fixture.gguf");
        using var good = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { is_sleeping = false, model_path = path }));
        Assert.NotNull(await OllamaOwnedTextResidency.ReadAwakePropsAsync(good, path, CancellationToken.None));

        using var oversized = new MemoryStream(Encoding.UTF8.GetBytes("""{"is_sleeping":false,"padding":""" + '"'
            + new string('x', OllamaOwnedTextResidency.MaximumPropsBytes) + "\"}"));
        Assert.Null(await OllamaOwnedTextResidency.ReadAwakePropsAsync(oversized, path, CancellationToken.None));
    }
    [Theory]
    [InlineData("normal", true, 8192)]
    [InlineData("matching-content-length", true, 8192)]
    [InlineData("matching-alias", true, 8192)]
    [InlineData("foreign-alias", true, null)]
    [InlineData("unknown-alias", true, null)]
    [InlineData("no-path", true, null)]
    [InlineData("foreign-path", false, null)]
    [InlineData("no-context", true, null)]
    [InlineData("zero-context", true, null)]
    [InlineData("string-context", true, null)]
    [InlineData("conflicting-context", true, null)]
    [InlineData("case-alias", true, null)]
    [InlineData("ranged", true, null)]
    [InlineData("partial", true, null)]
    [InlineData("contradictory-content-length", true, null)]
    [InlineData("wrong-media-type", true, null)]
    public async Task Resident_row_projects_only_the_same_whole_props_per_slot_context(
        string scenario, bool resident, int? expected)
    {
        string path = Path.GetFullPath("fixture.gguf");
        var props = new Dictionary<string, object?>
        {
            ["is_sleeping"] = false,
            ["model_path"] = path,
            ["total_slots"] = 4,
            ["default_generation_settings"] = new { n_ctx = 8192 }
        };
        switch (scenario)
        {
            case "matching-alias":
            case "unknown-alias": props["model_alias"] = "bound"; break;
            case "foreign-alias": props["model_alias"] = "other"; break;
            case "no-path": props.Remove("model_path"); break;
            case "foreign-path": props["model_path"] = Path.GetFullPath("different.gguf"); break;
            case "no-context": props.Remove("default_generation_settings"); break;
            case "zero-context": props["default_generation_settings"] = new { n_ctx = 0 }; break;
            case "string-context": props["default_generation_settings"] = new { n_ctx = "8192" }; break;
            case "conflicting-context": props["n_ctx"] = 32768; break;
            case "case-alias": props["Default_generation_settings"] = new { n_ctx = 32768 }; break;
        }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(props);
        using var content = new MemoryStream(bytes);
        using var response = new HttpResponseMessage(scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new StreamContent(content)
        };
        response.Content.Headers.ContentType = new(scenario == "wrong-media-type" ? "text/html" : "application/json");
        if (scenario == "ranged") response.Content.Headers.ContentRange = new(0, bytes.Length - 1, bytes.Length * 2);
        if (scenario == "matching-content-length") response.Content.Headers.ContentLength = bytes.Length;
        if (scenario == "contradictory-content-length") response.Content.Headers.ContentLength = bytes.Length - 1;
        string? alias = scenario == "unknown-alias" ? null : "bound";

        var observation = await OllamaOwnedTextResidency.ReadPropsResponseAsync(response, content, path, alias,
            CancellationToken.None);
        Assert.Equal(resident, observation is not null);
        if (observation is null) return;
        var row = OllamaCompatibilityEndpoints.DescribeRunningModel("local-default", observation.ModelPath,
            observation.ContextLength);
        Assert.Equal("local-default", row["model"]);
        if (expected is int exact)
            Assert.Equal(exact, row["context_length"]);
        else
            Assert.False(row.ContainsKey("context_length"));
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
