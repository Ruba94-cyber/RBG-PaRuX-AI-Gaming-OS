using PaRuX.Contracts;
using System.Net;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SimpleCandidateEvaluationTests
{
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://localhost:1234"),
        "fixture", 5, 6, 7, "fixture", "fixture");
    private static readonly string CandidateKey = new('a', 64);
    private static readonly string Sha = new('b', 64);
    private static readonly string Revision = new('c', 40);
    private static readonly string Job = new('d', 32);
    private static readonly DateTime Now = new(2026, 6, 20, 10, 0, 0, DateTimeKind.Utc);

    private static GeneralChatCandidateReview Candidate(string? sha = null) => new(
        new(CandidateKey, new("model.gguf", "private fixture", 128, Now), "fixture/model", Revision,
            "model.gguf", "https://fixture.invalid", sha ?? Sha), Now, "apache-2.0", "declared",
        "apache-2.0", Now, false, false, null);

    private static Task<SimpleCandidateEvaluation.Capability?> Supported(WorkflowQueueIdentity peer, CancellationToken ct) =>
        Task.FromResult<SimpleCandidateEvaluation.Capability?>(new(StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol));

    [Fact]
    public void SinglePickerFreezesOnlyTheConfirmedModelFromBoundedEvaluationOptions()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.SimpleCandidateEvaluation.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int from = view.IndexOf("private async Task ReviewSimpleEvaluationAsync", StringComparison.Ordinal);
        int to = view.IndexOf("private static Task<SimpleCandidateEvaluation.StartReply>", from, StringComparison.Ordinal);
        string handler = view[from..to];
        Assert.Contains("SimpleTrendingReview.CaptureBatchOptions(", handler);
        Assert.Contains("cohort.Select([chooser.SelectedIndex])", handler);
        Assert.Contains("selected.ReviewedAt(0) != shown", handler);
        Assert.Contains("selected.Matches(_discoveryCatalog", handler);
        Assert.DoesNotContain("cohort.Matches(_discoveryCatalog", handler);
    }

    [Fact]
    public void SimpleViewArmsUnconfirmedStartOnlyAtTheStartTransport()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.SimpleCandidateEvaluation.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int from = view.IndexOf("private async Task ReviewSimpleEvaluationAsync", StringComparison.Ordinal);
        int to = view.IndexOf("private static Task<SimpleCandidateEvaluation.StartReply>", from, StringComparison.Ordinal);
        string handler = view[from..to];
        const string arm = "_simpleEvaluationUnconfirmed = true;";
        Assert.Equal(handler.IndexOf(arm, StringComparison.Ordinal), handler.LastIndexOf(arm, StringComparison.Ordinal));
        var order = new[]
        {
            "assessment.StartAsync(", "CheckEvaluationOnlyCapabilityAsync,",
            "(core, key, request, token) =>", arm, "return StartReviewedSimpleEvaluationAsync(core, key, request, token);",
            "if (outcome?.Accepted", "else if (outcome?.KnownRefusal", "else if (Owns()) result.Text = _simpleEvaluationUnconfirmed ?"
        };
        int cursor = -1;
        foreach (string marker in order)
        {
            int next = handler.IndexOf(marker, cursor + 1, StringComparison.Ordinal);
            Assert.True(next > cursor, marker);
            cursor = next;
        }
    }

    [Fact]
    public void SingleStopRequiresItsExactAcceptedReceiptAndUsesReviewedTransport()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.SimpleCandidateEvaluation.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        Assert.Contains("stop.Click += async (_, _) => await StopSimpleEvaluationAsync(stop);", view);
        Assert.Contains("_simpleEvaluationStopRequest = new(accepted);", view);
        int start = view.IndexOf("private async Task StopSimpleEvaluationAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task CheckSimpleEvaluationAsync", start, StringComparison.Ordinal);
        string handler = view[start..end];
        Assert.Contains("stop.Receipt == _simpleEvaluationReceipt", handler);
        Assert.Contains("ReferenceEquals(source, _simpleEvaluationStop)", handler);
        Assert.Contains("ReferenceEquals(operation, _simpleEvaluationOperation)", handler);
        Assert.True(handler.IndexOf("await ConfirmSimpleCohortAsync", StringComparison.Ordinal)
            < handler.IndexOf("await stop.SendOnceAsync", StringComparison.Ordinal));
        Assert.Contains("SendSimpleCohortStopAsync, () => DateTime.UtcNow, operation.Token", handler);
        Assert.DoesNotContain("StartReviewedSimpleEvaluationAsync", handler);
    }

    private static SimpleCandidateEvaluation.Receipt StopReceipt() =>
        new(Job, CandidateKey, Peer) { ReviewedCandidate = Candidate() };

    private static CandidateEvaluationJobStatus StopStatus(string status = "Cancelling", string? error = null,
        DateTime? completed = null) => new()
    {
        JobId = Job, CandidateKey = CandidateKey, QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
        Capability = CandidateEvaluationScope.GeneralChatCapability, QualitySuiteId = CandidateEvaluationScope.GeneralChatSuiteId,
        QualitySuiteVersion = CandidateEvaluationScope.GeneralChatSuiteVersion,
        QualityProfileVersion = CandidateEvaluationScope.GeneralChatQualityProfileVersion,
        Status = status, ErrorCode = error, StartedUtc = Now.AddMinutes(-1), CompletedUtc = completed
    };

    [Theory]
    [InlineData("declined")]
    [InlineData("retired")]
    [InlineData("foreign")]
    [InlineData("cancelled")]
    [InlineData("missing candidate")]
    [InlineData("aliased job")]
    public async Task SingleStopRefusesBeforeTransportWhenReceiptOrConsentIsUnavailable(string kind)
    {
        using var owner = new CancellationTokenSource();
        if (kind == "cancelled") owner.Cancel();
        var receipt = kind switch
        {
            "missing candidate" => StopReceipt() with { ReviewedCandidate = null },
            "aliased job" => StopReceipt() with { JobId = Job.ToUpperInvariant() },
            _ => StopReceipt()
        };
        var request = new SimpleCandidateEvaluation.StopRequest(receipt);
        int calls = 0;
        var result = await request.SendOnceAsync(kind != "declined", () => kind != "retired",
            () => kind != "foreign" ? Peer : Peer with { BootstrapUtcTicks = 99 },
            (_, _) => { calls++; return Task.FromResult(StopStatus()); }, () => Now, owner.Token);
        Assert.Equal(SimpleCandidateEvaluation.StopResult.NotSent, result);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("cancelling", "Requested")]
    [InlineData("cancelled", "Stopped")]
    [InlineData("finished", "AlreadyFinished")]
    [InlineData("wrong job", "Unconfirmed")]
    [InlineData("wrong suite", "Unconfirmed")]
    [InlineData("future terminal", "Unconfirmed")]
    [InlineData("nonterminal", "Unconfirmed")]
    [InlineData("lost response", "Unconfirmed")]
    [InlineData("changed Core", "Unconfirmed")]
    [InlineData("retired", "Unconfirmed")]
    [InlineData("cancelled token", "Unconfirmed")]
    public async Task SingleStopNeverRetriesAndOnlyCreditsExactStatus(string kind, string expected)
    {
        using var owner = new CancellationTokenSource();
        var receipt = StopReceipt();
        var request = new SimpleCandidateEvaluation.StopRequest(receipt);
        WorkflowQueueIdentity? current = Peer;
        bool owns = true;
        int calls = 0;
        Task<CandidateEvaluationJobStatus> Send(SimpleCandidateEvaluation.Receipt actual, CancellationToken token)
        {
            Assert.Same(receipt, actual);
            Assert.Equal(owner.Token, token);
            calls++;
            var status = StopStatus();
            switch (kind)
            {
                case "cancelled": status = StopStatus("Cancelled", "cancelled", Now); break;
                case "finished": status = StopStatus("Completed", completed: Now); break;
                case "wrong job": status.JobId = new('e', 32); break;
                case "wrong suite": status.QualitySuiteId = "different suite"; break;
                case "future terminal": status = StopStatus("Cancelled", "cancelled", Now.AddSeconds(1)); break;
                case "nonterminal": status.Status = "Running"; break;
                case "lost response": throw new HttpRequestException();
                case "changed Core": current = null; break;
                case "retired": owns = false; break;
                case "cancelled token": owner.Cancel(); break;
            }
            return Task.FromResult(status);
        }

        Assert.Equal(expected, (await request.SendOnceAsync(true, () => owns, () => current, Send,
            () => Now, owner.Token)).ToString());
        Assert.False(request.CanRequest);
        Assert.Equal(SimpleCandidateEvaluation.StopResult.NotSent,
            await request.SendOnceAsync(true, () => true, () => Peer, Send, () => Now, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SingleStopInFlightCannotBeDuplicated()
    {
        var request = new SimpleCandidateEvaluation.StopRequest(StopReceipt());
        var reply = new TaskCompletionSource<CandidateEvaluationJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<CandidateEvaluationJobStatus> Send(SimpleCandidateEvaluation.Receipt _, CancellationToken __)
        { calls++; return reply.Task; }
        var pending = request.SendOnceAsync(true, () => true, () => Peer, Send, () => Now, default);
        Assert.Equal(SimpleCandidateEvaluation.StopResult.NotSent,
            await request.SendOnceAsync(true, () => true, () => Peer, Send, () => Now, default));
        reply.SetResult(StopStatus());
        Assert.Equal(SimpleCandidateEvaluation.StopResult.Requested, await pending);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SingleStopDisablesOnlyAfterAnExactTerminalOrCancellingObservation()
    {
        var request = new SimpleCandidateEvaluation.StopRequest(StopReceipt());
        var foreign = StopStatus("Completed", completed: Now);
        foreign.JobId = new('e', 32);
        request.Observe(foreign, Now);
        request.Observe(StopStatus("Completed", completed: Now.AddSeconds(1)), Now);
        Assert.True(request.CanRequest);
        request.Observe(StopStatus("Completed", completed: Now), Now);
        Assert.False(request.CanRequest);
        var cancelling = new SimpleCandidateEvaluation.StopRequest(StopReceipt());
        cancelling.Observe(StopStatus(), Now);
        Assert.False(cancelling.CanRequest);
    }

    [Fact]
    public async Task ConfirmedRunSendsExactGeneralChatPurposeAndPinOnce()
    {
        var operation = new SimpleCandidateEvaluation(Candidate(), Peer);
        int calls = 0;
        Task<SimpleCandidateEvaluation.StartReply> Send(WorkflowQueueIdentity peer, string candidate,
            StartCandidateEvaluationJobRequest request, CancellationToken _)
        {
            calls++;
            Assert.Equal(Peer, peer);
            Assert.Equal(CandidateKey, candidate);
            Assert.Equal("model.gguf", request.ManagedFileName);
            Assert.Equal(CandidateEvaluationScope.GeneralChatQualityProfileId, request.QualityProfileId);
            Assert.True(request.EvaluationOnly);
            Assert.True(request.TryResolveReviewedPublisherPin(out var pin));
            Assert.True(pin!.Matches(Revision, Sha, 128));
            return Task.FromResult(new SimpleCandidateEvaluation.StartReply(Job));
        }
        var reply = await operation.StartAsync(true, () => true, () => Peer, Supported, Send, default);
        Assert.Equal(new SimpleCandidateEvaluation.Receipt(Job, CandidateKey, Peer) { ReviewedCandidate = operation.Candidate }, reply!.Accepted);
        Assert.Null(await operation.StartAsync(true, () => true, () => Peer, Supported, Send, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ExplicitEvaluationOnlyFlagIsOnWireAndNotAcceptedForOtherPurposes()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var normal = new StartCandidateEvaluationJobRequest { ManagedFileName = "model.gguf" };
        Assert.DoesNotContain("evaluationOnly", System.Text.Json.JsonSerializer.Serialize(normal, options));
        normal.EvaluationOnly = true;
        Assert.Contains("\"evaluationOnly\":true", System.Text.Json.JsonSerializer.Serialize(normal, options));
        Assert.False(normal.TryResolveReviewedPublisherPin(out _));
        var accepted = System.Text.Json.JsonSerializer.Deserialize<SimpleCandidateEvaluation.StartReply>(
            "{\"jobId\":\"" + Job + "\"}", options);
        var conflict = System.Text.Json.JsonSerializer.Deserialize<SimpleCandidateEvaluation.StartReply>(
            "{\"error\":\"evaluation_busy\"}", options);
        Assert.Equal(Job, accepted!.JobId);
        Assert.Equal("evaluation_busy", conflict!.Error);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("stale")]
    [InlineData("peer")]
    [InlineData("pin")]
    [InlineData("token")]
    public async Task NoDispatchWithoutAllReviewGates(string mode)
    {
        var operation = new SimpleCandidateEvaluation(Candidate(mode == "pin" ? "unknown" : Sha), Peer);
        Assert.Null(await operation.StartAsync(mode != "cancel", () => mode != "stale",
            () => mode == "peer" ? Peer with { ProcessId = 11 } : Peer, Supported,
            (_, _, _, _) => throw new InvalidOperationException("unexpected dispatch"),
            new CancellationToken(mode == "token")));
    }

    [Theory]
    [InlineData("candidate_evaluation_on_battery", true)]
    [InlineData("candidate_evaluation_power_unknown", true)]
    [InlineData("AI paused by Gaming — Return to AI.", true)]
    [InlineData("evaluation_busy", true)]
    [InlineData("candidate_evaluation_reviewed_pin_changed", true)]
    [InlineData("unrecognized_error", false)]
    [InlineData(null, false)]
    public async Task CoreRefusalsNeverBecomeJobReceipts(string? error, bool known)
    {
        var operation = new SimpleCandidateEvaluation(Candidate(), Peer);
        var reply = await operation.StartAsync(true, () => true, () => Peer, Supported,
            (_, _, _, _) => Task.FromResult(new SimpleCandidateEvaluation.StartReply(null, error)), default);
        Assert.NotNull(reply);
        Assert.Null(reply.Accepted);
        Assert.Equal(known ? error : null, reply.KnownRefusal);
    }

    [Theory]
    [InlineData("bad-id", "evaluation_busy", false)]
    [InlineData("dddddddddddddddddddddddddddddddd", "candidate_evaluation_on_battery", false)]
    [InlineData("00000000000000000000000000000000", null, false)]
    [InlineData(null, "evaluation_busy", true)]
    public async Task Ambiguous_or_retired_start_reply_cannot_clear_unconfirmed_dispatch(
        string? jobId, string? error, bool retireReview)
    {
        var operation = new SimpleCandidateEvaluation(Candidate(), Peer);
        bool current = true;
        var reply = await operation.StartAsync(true, () => current, () => Peer, Supported, (_, _, _, _) =>
        {
            current = !retireReview;
            return Task.FromResult(new SimpleCandidateEvaluation.StartReply(jobId, error));
        }, default);
        Assert.NotNull(reply);
        Assert.Null(reply.Accepted);
        Assert.Null(reply.KnownRefusal);
        Assert.Null(await operation.StartAsync(true, () => true, () => Peer, Supported,
            (_, _, _, _) => throw new InvalidOperationException("unexpected repeat dispatch"), default));
    }

    [Theory]
    [InlineData(202, """{"jobId":"dddddddddddddddddddddddddddddddd"}""", true, null)]
    [InlineData(409, """{"error":"evaluation_busy"}""", false, "evaluation_busy")]
    [InlineData(409, """{"jobId":"dddddddddddddddddddddddddddddddd"}""", false, null)]
    [InlineData(200, """{"jobId":"dddddddddddddddddddddddddddddddd"}""", false, null)]
    [InlineData(202, """{"error":"evaluation_busy"}""", false, null)]
    [InlineData(202, """{"JobId":"dddddddddddddddddddddddddddddddd"}""", false, null)]
    [InlineData(202, """{"jobId":"DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD"}""", false, null)]
    [InlineData(202, """{"jobId":"dddddddddddddddddddddddddddddddd","jobId":"dddddddddddddddddddddddddddddddd"}""", false, null)]
    [InlineData(202, """{"jobId":"dddddddddddddddddddddddddddddddd","error":null}""", false, null)]
    [InlineData(409, """{"error":"evaluation_busy","Error":"evaluation_busy"}""", false, null)]
    [InlineData(409, """{"error":"evaluation_busy","jobId":null}""", false, null)]
    [InlineData(409, """{"error":"evaluation_busy","confirmedServiceRefusal":true}""", false, null)]
    [InlineData(503, """{"jobId":"dddddddddddddddddddddddddddddddd"}""", false, null)]
    public async Task Start_status_and_unique_canonical_payload_must_agree(
        int status, string json, bool accepted, string? refusal)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        var evaluation = new SimpleCandidateEvaluation(Candidate(), Peer);
        var outcome = await evaluation.StartAsync(true, () => true, () => Peer, Supported,
            (_, _, _, token) => SimpleCandidateEvaluation.ReadStartResponseAsync(response, token), default);
        Assert.NotNull(outcome);
        Assert.Equal(accepted ? Job : null, outcome.Accepted?.JobId);
        Assert.Equal(refusal, outcome.KnownRefusal);
    }

    [Theory]
    [InlineData(503, "{\"error\":\"evaluation_history_unavailable\"}", "evaluation_history_unavailable")]
    [InlineData(503, "{\"error\":\"server_stopping\"}", "server_stopping")]
    [InlineData(409, "{\"error\":\"server_stopping\"}", null)]
    [InlineData(202, "{\"error\":\"server_stopping\"}", null)]
    [InlineData(503, "{\"error\":\"unknown_failure\"}", null)]
    [InlineData(503, "{\"error\":\"server_stopping\",\"jobId\":null}", null)]
    [InlineData(503, "{\"error\":\"server_stopping\",\"jobId\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}", null)]
    [InlineData(503, "{\"error\":\"server_stopping\",\"error\":\"server_stopping\"}", null)]
    [InlineData(503, "{\"Error\":\"server_stopping\"}", null)]
    [InlineData(503, "{\"error\":", null)]
    [InlineData(503, "", null)]
    public async Task OnlyAnExactServiceUnavailableBodyFromTheOwnedCoreProvesNoRun(
        int status, string json, string? expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        var operation = new SimpleCandidateEvaluation(Candidate(), Peer);
        var result = await operation.StartAsync(true, () => true, () => Peer, Supported,
            (_, _, _, token) => SimpleCandidateEvaluation.ReadStartResponseAsync(response, token), default);
        Assert.NotNull(result);
        Assert.Null(result.Accepted);
        Assert.Equal(expected, result.KnownRefusal);
    }

    [Theory]
    [InlineData(202, false)]
    [InlineData(202, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    public async Task Start_refuses_partial_or_inconsistent_json_framing(int status, bool range)
    {
        string json = status == 202 ? "{\"jobId\":\"" + new string('a', 32) + "\"}"
            : "{\"error\":\"server_stopping\"}";
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
        if (range) response.Content.Headers.TryAddWithoutValidation("Content-Range", "malformed");
        else response.Content.Headers.ContentLength = json.Length + 1;
        var reply = await SimpleCandidateEvaluation.ReadStartResponseAsync(response, default);
        Assert.Null(reply.JobId);
        Assert.Null(reply.Error);
        Assert.False(reply.ConfirmedServiceRefusal);
    }

    [Theory]
    [InlineData("text/plain", 0)]
    [InlineData("application/json", 4096)]
    public async Task UnboundedOrNonJsonServiceRefusalDoesNotProveNoRun(string mediaType, int leadingSpaces)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent(new string(' ', leadingSpaces) + "{\"error\":\"server_stopping\"}",
                System.Text.Encoding.UTF8, mediaType)
        };
        var parsed = await SimpleCandidateEvaluation.ReadStartResponseAsync(response, default);
        Assert.False(parsed.ConfirmedServiceRefusal);
        Assert.Null(parsed.Error);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("review")]
    [InlineData("token")]
    [InlineData("not_attested_503")]
    [InlineData("lost")]
    public async Task AChangedOrUnconfirmedRequestCannotCreditEvenARecognizedRefusal(string reason)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        { Content = new StringContent("{\"error\":\"server_stopping\"}", System.Text.Encoding.UTF8, "application/json") };
        var operation = new SimpleCandidateEvaluation(Candidate(), Peer);
        var current = Peer;
        bool review = true;
        using var cancellation = new CancellationTokenSource();
        async Task<SimpleCandidateEvaluation.StartReply> Dispatch(
            WorkflowQueueIdentity _, string __, StartCandidateEvaluationJobRequest ___, CancellationToken token)
        {
            if (reason == "lost") throw new HttpRequestException("inert request lost");
            if (reason == "not_attested_503") return new(null, "server_stopping");
            var reply = await SimpleCandidateEvaluation.ReadStartResponseAsync(response, token);
            if (reason == "peer") current = Peer with { ProcessId = 42 };
            if (reason == "review") review = false;
            if (reason == "token") cancellation.Cancel();
            return reply;
        }
        var pending = operation.StartAsync(true, () => review, () => current, Supported, Dispatch, cancellation.Token);
        if (reason == "lost")
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => pending);
            return;
        }
        var result = await pending;
        Assert.NotNull(result);
        Assert.Null(result.Accepted);
        Assert.Null(result.KnownRefusal);
    }

    [Fact]
    public async Task OldCoreAcceptanceCannotBindAReplacementProcess()
    {
        var operation = new SimpleCandidateEvaluation(Candidate(), Peer);
        var current = Peer;
        var reply = await operation.StartAsync(true, () => true, () => current, Supported, (_, _, _, _) =>
        {
            current = Peer with { ProcessId = 11 };
            return Task.FromResult(new SimpleCandidateEvaluation.StartReply(Job));
        }, default);
        Assert.NotNull(reply);
        Assert.Null(reply.Accepted);
        Assert.Null(reply.KnownRefusal);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-version")]
    [InlineData("changed-peer")]
    [InlineData("changed-review")]
    public async Task CapabilityMustBePositiveAndFromThePeerStillOwnedAtDispatch(string mode)
    {
        var run = new SimpleCandidateEvaluation(Candidate(), Peer);
        var current = Peer;
        bool owns = true;
        string reason = mode is "missing" or "wrong-version" ? "evaluation_only_not_supported" : "review_changed_before_dispatch";
        var result = await run.StartAsync(true, () => owns, () => current, (reviewed, _) =>
        {
            Assert.Equal(Peer, reviewed);
            if (mode == "changed-peer") current = Peer with { ProcessId = 104 };
            if (mode == "changed-review") owns = false;
            return Task.FromResult<SimpleCandidateEvaluation.Capability?>(mode switch
            {
                "missing" => null,
                "wrong-version" => new("future"),
                _ => new(StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol)
            });
        }, (_, _, _, _) => throw new InvalidOperationException("unexpected POST"), default);
        Assert.Equal(reason, result?.KnownRefusal);
        Assert.Null(result?.Accepted);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("candidate", false)]
    [InlineData("job", false)]
    [InlineData("profile", false)]
    public void StatusMustDescribeExactAcceptedPurposeAndJob(string mode, bool expected)
    {
        var receipt = new SimpleCandidateEvaluation.Receipt(Job, CandidateKey, Peer);
        Assert.Equal(expected, receipt.Matches(new()
        {
            JobId = mode == "job" ? "different" : Job,
            CandidateKey = mode == "candidate" ? "another" : CandidateKey,
            QualityProfileId = mode == "profile" ? CandidateEvaluationScope.ChatInstructionFollowingQualityProfileId
                : CandidateEvaluationScope.GeneralChatQualityProfileId
        }));
    }
}
