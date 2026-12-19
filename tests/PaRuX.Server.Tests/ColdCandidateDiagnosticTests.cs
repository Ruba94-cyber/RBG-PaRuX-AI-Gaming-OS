using System;
using System.Linq;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ColdCandidateDiagnosticTests
{
    private static readonly DateTime Utc = new(2026, 12, 1, 1, 2, 0, DateTimeKind.Utc);
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://127.0.0.1:1234"), "synthetic-token", 1, 2, 3, "fake.exe", "fake-bootstrap");
    private static readonly GeneralChatCandidateReview Review = new(
        new DiscoverSpeedTarget(new string('b', 64), new DiscoverLocalFile("sample.gguf", "sample.gguf", 7, Utc),
            "org/example", new string('a', 40), "sample.gguf", "https://example.invalid/sample.gguf", new string('c', 64)),
        Utc, "MIT", "declared", "MIT", Utc, false, false, null);
    private static readonly ColdCandidateDiagnostic.Capability Supported = new(
        StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol, ColdCandidateDiagnostic.Recipe);
    private static readonly string Id = "0123456789abcdef0123456789abcdef";
    private static readonly ColdCandidateDiagnostic.Receipt Receipt = new(Id, Review.File, Peer);
    private static readonly ColdCandidateDiagnostic.Status Cold = new(
        Id, Review.File.CandidateKey, ColdCandidateDiagnostic.Recipe, "Completed", Utc, Utc.AddMinutes(1), "ColdObserved", 3);

    [Theory]
    [InlineData("old")]
    [InlineData("wrong-version")]
    [InlineData("not-confirmed")]
    [InlineData("replaced-peer")]
    [InlineData("retired-visit")]
    public async Task No_start_without_current_owner_affirmative_consent_and_exact_capability(string scenario)
    {
        var attempt = new ColdCandidateDiagnostic(Review, Peer);
        var status = await attempt.StartAsync(scenario switch
        {
            "old" => Supported with { PerformanceRecipe = null },
            "wrong-version" => Supported with { PerformanceRecipe = "parux.candidate.performance.cold.v2" },
            _ => Supported
        }, scenario != "not-confirmed", () => scenario != "retired-visit",
            () => scenario != "replaced-peer" ? Peer : Peer with { ProcessStartUtcTicks = 9 },
            () => throw new InvalidOperationException("Dispatched"),
            (_, _, _, _) => throw new InvalidOperationException("POST"), CancellationToken.None);
        Assert.Null(status);
    }

    [Fact]
    public async Task Exact_body_is_compatible_with_cold_wire_without_losing_the_existing_publisher_pin()
    {
        var attempt = new ColdCandidateDiagnostic(Review, Peer);
        int posts = 0;
        int dispatches = 0;
        var result = await attempt.StartAsync(Supported, true, () => true, () => Peer, () => dispatches++,
            (peer, key, request, _) =>
            {
                Assert.Equal(1, dispatches);
                posts++;
                Assert.Equal(Peer, peer);
                Assert.Equal(Review.File.CandidateKey, key);
                var json = JsonSerializer.SerializeToElement(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Assert.Equal(7, json.EnumerateObject().Count());
                Assert.Equal(ColdCandidateDiagnostic.Recipe, json.GetProperty("performanceRecipe").GetString());
                Assert.True(json.GetProperty("evaluationOnly").GetBoolean());
                Assert.True(PaRuX.Server.CandidateColdDiagnosticWire.TryDecode(json,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web), out var incoming, out bool cold));
                Assert.True(cold);
                Assert.Equal(Review.File.LocalFile.FileName, incoming.ManagedFileName);
                Assert.True(incoming.TryResolveReviewedPublisherPin(out var pin));
                Assert.True(pin!.Matches(Review.File.Revision, Review.File.Sha256, Review.File.LocalFile.SizeBytes));
                return Task.FromResult(new ColdCandidateDiagnostic.StartReply(Id));
            }, CancellationToken.None);
        Assert.Equal(Receipt, result!.Receipt);
        Assert.Equal(1, posts);
        Assert.Null(await attempt.StartAsync(Supported, true, () => true, () => Peer,
            () => throw new InvalidOperationException("Replay"),
            (_, _, _, _) => throw new InvalidOperationException("Replay"), CancellationToken.None));
    }

    [Fact]
    public async Task Peer_replacement_after_post_remains_unconfirmed_never_retried()
    {
        bool retired = false;
        var attempt = new ColdCandidateDiagnostic(Review, Peer);
        var result = await attempt.StartAsync(Supported, true, () => true,
            () => retired ? Peer with { ProcessId = 9 } : Peer, () => { },
            (_, _, _, _) =>
            {
                retired = true;
                return Task.FromResult(new ColdCandidateDiagnostic.StartReply(Id));
            }, CancellationToken.None);
        Assert.Null(result!.Receipt);
        Assert.Null(result.KnownRefusal);
        Assert.Null(await attempt.StartAsync(Supported, true, () => true, () => Peer,
            () => throw new InvalidOperationException("Replay"),
            (_, _, _, _) => throw new InvalidOperationException("Replay"), CancellationToken.None));
    }

    [Theory]
    [InlineData(404, """{"error":"candidate_not_found"}""", "candidate_not_found")]
    [InlineData(503, """{"error":"evaluation_history_unavailable"}""", "evaluation_history_unavailable")]
    [InlineData(503, """{"error":"server_stopping"}""", "server_stopping")]
    [InlineData(409, """{"error":"discovery_catalog_invalid"}""", "discovery_catalog_invalid")]
    [InlineData(409, """{"error":"evaluation_busy"}""", "evaluation_busy")]
    [InlineData(503, """{"error":"proxy_unavailable"}""", null)]
    [InlineData(503, """{"error":"candidate_not_found"}""", null)]
    [InlineData(404, """{"error":"evaluation_history_unavailable"}""", null)]
    [InlineData(202, """{"error":"candidate_not_found"}""", null)]
    [InlineData(503, """{"error":"server_stopping","jobId":null}""", null)]
    [InlineData(503, """{"Error":"server_stopping"}""", null)]
    public async Task Only_documented_status_and_exact_body_confirm_a_cold_start_refusal(
        int status, string body, string? expected)
    {
        using var response = new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status);
        response.Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
        int dispatches = 0;
        var diagnostic = new ColdCandidateDiagnostic(Review, Peer);
        var outcome = await diagnostic.StartAsync(Supported, true, () => true, () => Peer,
            () => dispatches++, (_, _, _, ct) => ColdCandidateDiagnostic.ReadStartReplyAsync(response, ct),
            CancellationToken.None);
        Assert.NotNull(outcome);
        Assert.Equal(expected, outcome.KnownRefusal);
        Assert.Null(outcome.Receipt);
        Assert.Null(await diagnostic.StartAsync(Supported, true, () => true, () => Peer,
            () => throw new InvalidOperationException("Replay"),
            (_, _, _, _) => throw new InvalidOperationException("Replay"), CancellationToken.None));
        Assert.Equal(1, dispatches);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(202, true)]
    [InlineData(503, false)]
    public async Task Only_accepted_status_with_the_exact_job_id_can_supply_a_receipt(int status, bool accepted)
    {
        using var response = new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status);
        response.Content = new System.Net.Http.StringContent(
            JsonSerializer.Serialize(new { jobId = Id }), System.Text.Encoding.UTF8, "application/json");
        var review = new ColdCandidateDiagnostic(Review, Peer);
        var outcome = await review.StartAsync(Supported, true, () => true, () => Peer,
            () => { }, (_, _, _, ct) => ColdCandidateDiagnostic.ReadStartReplyAsync(response, ct), CancellationToken.None);
        Assert.Null(outcome!.KnownRefusal);
        Assert.Equal(accepted ? Receipt : null, outcome.Receipt);
    }

    [Fact]
    public async Task Duplicate_refusal_fields_do_not_clear_an_unconfirmed_start()
    {
        using var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        response.Content = new System.Net.Http.StringContent(
            """{"error":"server_stopping","error":"server_stopping"}""", System.Text.Encoding.UTF8, "application/json");
        var review = new ColdCandidateDiagnostic(Review, Peer);
        await Assert.ThrowsAsync<JsonException>(() => review.StartAsync(Supported, true, () => true, () => Peer,
            () => { }, (_, _, _, ct) => ColdCandidateDiagnostic.ReadStartReplyAsync(response, ct), CancellationToken.None));
        Assert.Null(await review.StartAsync(Supported, true, () => true, () => Peer,
            () => throw new InvalidOperationException("Replay"),
            (_, _, _, _) => throw new InvalidOperationException("Replay"), CancellationToken.None));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("key")]
    [InlineData("recipe")]
    [InlineData("count")]
    [InlineData("state")]
    [InlineData("missing-completion")]
    public void Cold_label_requires_exact_recipe_id_candidate_and_verified_terminal_shape(string scenario)
    {
        var altered = scenario switch
        {
            "id" => Cold with { JobId = new string('9', 32) },
            "key" => Cold with { CandidateKey = new string('9', 64) },
            "recipe" => Cold with { PerformanceRecipe = null },
            "count" => Cold with { Repetitions = 2 },
            "state" => Cold with { State = "Running" },
            _ => Cold with { CompletedUtc = null }
        };
        Assert.False(Receipt.Matches(altered));
        Assert.True(Receipt.Matches(Cold));
        Assert.True(Receipt.Matches(Cold with { CacheOutcome = "Unknown" }));
        Assert.True(Receipt.Matches(Cold with { CacheOutcome = "ReuseObserved" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_exact_recipe_specific_status_or_stop_route_can_observe_this_receipt(bool stop)
    {
        int calls = 0;
        var status = await ColdCandidateDiagnostic.ReadOrStopAsync(Receipt, stop, () => true, () => Peer,
            (peer, route, cancel, _) =>
            {
                calls++;
                Assert.Equal(Peer, peer);
                Assert.Equal(stop, cancel);
                Assert.Equal("/api/v1/models/evaluation-jobs/" + Id + "/cold-diagnostic" + (stop ? "/cancel" : ""), route);
                var body = JsonSerializer.Serialize(
                    new PaRuX.Server.CandidateColdJobStatus(Id, Review.File.CandidateKey, "Completed",
                        Utc, Utc.AddMinutes(1), "ColdObserved", 3, null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                return Task.FromResult(JsonSerializer.Deserialize<ColdCandidateDiagnostic.Status>(body,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
            }, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal(Cold, status);
    }

    [Fact]
    public async Task Stop_cannot_retarget_a_new_peer_or_accept_a_late_response_from_a_retired_visit()
    {
        Assert.Null(await ColdCandidateDiagnostic.ReadOrStopAsync(Receipt, true, () => true,
            () => Peer with { ProcessId = 3 }, (_, _, _, _) => throw new InvalidOperationException("Retarget"),
            CancellationToken.None));
        bool retired = false;
        Assert.Null(await ColdCandidateDiagnostic.ReadOrStopAsync(Receipt, true, () => !retired, () => Peer,
            (_, _, _, _) =>
            {
                retired = true;
                return Task.FromResult(Cold);
            }, CancellationToken.None));
    }    [Fact]
    public void Advanced_card_confirm_and_visit_retirement_are_wired_without_routine_evaluation_or_core_start()
    {
        string view = ReadView("ModelHubView.cs");
        string tabs = ReadView("ModelHubView.Tabs.cs");
        string card = ReadView("ModelHubView.ColdCandidateDiagnostic.cs");
        foreach (string source in new[] { view, tabs, card })
            Assert.Empty(CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))
                .GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        Assert.Contains("AddColdCandidateDiagnostic(card, candidate.Key, managedMatch.FileName)", view);
        Assert.Contains("RetireColdDiagnosticView();", tabs);
        Assert.Contains("RetireColdDiagnosticView();", view);
        Assert.Contains("!_isAdvancedMode || CorporateMode.IsActive || _activeTab != ModelHubTab.Text", card);
        Assert.Contains("GeneralChatCandidateReview.Matches(review, CurrentGeneralChatCandidateReview(key, fileName))", card);
        Assert.Contains("CurrentGeneralChatCandidateReview(key, fileName)?.File == exact.File", card);
        Assert.Contains("readResponse: ColdCandidateDiagnostic.ReadStartReplyAsync", card);
        Assert.DoesNotContain("EnsureRunningAsync", card);
        Assert.DoesNotContain("StartCandidateEvaluationJobAsync", card);
        Assert.DoesNotContain("_candidateJobStatuses[", card);
        Assert.True(card.IndexOf("if (!capability.Supported)", StringComparison.Ordinal)
            < card.IndexOf("await dialog.ShowAsync()", StringComparison.Ordinal));
        Assert.True(card.IndexOf("consent != ContentDialogResult.Primary", StringComparison.Ordinal)
            < card.IndexOf("diagnostic.StartAsync", StringComparison.Ordinal));
    }

    private static string ReadView(string name)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException("App source fixture is unavailable.", name);
    }

}
