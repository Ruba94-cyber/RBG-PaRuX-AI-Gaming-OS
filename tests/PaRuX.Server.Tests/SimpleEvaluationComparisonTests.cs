using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SimpleEvaluationComparisonTests
{
    private static readonly DateTime Now = DateTime.UtcNow.AddMinutes(-5);
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://localhost:7000"), "fixture", 4, 5, 6, "fake", "fake");
    private static readonly string Job = new('a', 32);

    private static (ModelDiscoveryCatalog Catalog, Dictionary<string, GeneralChatCandidateReview> Rows,
        SimpleCandidateEvaluation.Receipt Receipt) Fixture()
    {
        var catalog = new ModelDiscoveryCatalog { LastBroadSuccessUtc = Now, LastSuccessUtc = Now };
        var rows = new Dictionary<string, GeneralChatCandidateReview>();
        foreach (char id in new[] { 'a', 'b', 'c' })
        {
            var candidate = new ModelDiscoveryCandidate
            {
                Key = new(id, 64), RepoId = "fixture/model-" + id, Revision = new('d', 40), RepoFilePath = id + ".gguf",
                DeclaredSizeBytes = 256, DeclaredSha256 = new(id, 64), DeclaredLicense = "apache-2.0",
                LastSeenUtc = Now, PinnedUrl = "fixture", DiscoveryCohorts = ["trending"],
                TrendingFeedPosition = 1, TrendingFeedRevision = new('d', 40),
                PublicUngatedVerified = true, PublisherDownloads = id
            };
            catalog.Candidates.Add(candidate);
            rows[candidate.Key] = new(new(candidate.Key, new(candidate.RepoFilePath, "fixture/" + candidate.RepoFilePath, 256, Now),
                candidate.RepoId, candidate.Revision, candidate.RepoFilePath, candidate.PinnedUrl, candidate.DeclaredSha256!),
                Now, candidate.DeclaredLicense, ModelLicenseMetadataStatus.Declared, candidate.DeclaredLicense, Now, false, false, null);
        }
        var evaluated = catalog.Candidates[0];
        return (catalog, rows, new(Job, evaluated.Key, Peer) { ReviewedCandidate = rows[evaluated.Key] });
    }

    private static CandidateEvaluationJobStatus Status(SimpleCandidateEvaluation.Receipt receipt) => new()
    {
        JobId = Job, CandidateKey = receipt.CandidateKey, Status = "Completed", Phase = "Done",
        QualityStatus = "Completed", PerformanceStatus = "Completed", QualityInvocationId = new('e', 32),
        PerformanceWorkloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
        PerformanceWorkloadVersion = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
        StartedUtc = Now.AddSeconds(1), CompletedUtc = Now.AddSeconds(2),
        Capability = CandidateEvaluationScope.GeneralChatCapability,
        QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
        QualityProfileVersion = CandidateEvaluationScope.GeneralChatQualityProfileVersion,
        QualitySuiteId = CandidateEvaluationScope.GeneralChatSuiteId,
        QualitySuiteVersion = CandidateEvaluationScope.GeneralChatSuiteVersion
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewed_status_wire_accepts_production_names_and_harmless_extensions(bool extension)
    {
        var receipt = Fixture().Receipt;
        var expected = Status(receipt);
        using var wire = System.Net.Http.Json.JsonContent.Create(expected);
        string json = await wire.ReadAsStringAsync();
        if (extension) json = "{\"extension\":{\"JobId\":\"ignored\"}," + json[1..];
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
        var actual = await SimpleCandidateEvaluation.ReadStatusResponseAsync(response, default);
        Assert.NotNull(SimpleEvaluationComparison.Capture(receipt, actual, Now.AddMinutes(2)));
        Assert.Equal(expected.JobId, actual.JobId);
    }

    [Theory]
    [InlineData("range")]
    [InlineData("too long")]
    [InlineData("too short")]
    public async Task Reviewed_status_wire_refuses_partial_or_inconsistent_json_framing(string framing)
    {
        var receipt = Fixture().Receipt;
        using var wire = System.Net.Http.Json.JsonContent.Create(Status(receipt));
        string json = await wire.ReadAsStringAsync();
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
        long expectedBytes = response.Content.Headers.ContentLength!.Value;
        if (framing == "range")
            response.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes 0-{expectedBytes - 1}/{expectedBytes + 1}");
        else
            response.Content.Headers.ContentLength = expectedBytes + (framing == "too long" ? 1 : -1);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(
            () => SimpleCandidateEvaluation.ReadStatusResponseAsync(response, default));
    }

    [Theory]
    [InlineData("\"jobId\":\"wrong\",")]
    [InlineData("\"JobId\":\"wrong\",")]
    [InlineData("\"qualityStatus\":\"Failed\",")]
    [InlineData("\"qualitySuiteVersion\":999,")]
    [InlineData("\"completedUtc\":null,")]
    [InlineData("\"decodeTokensPerSecond\":1,")]
    [InlineData("\"STATUS\":\"Cancelled\",")]
    public async Task Reviewed_status_wire_refuses_duplicate_or_case_aliased_evidence(string ambiguous)
    {
        var receipt = Fixture().Receipt;
        using var wire = System.Net.Http.Json.JsonContent.Create(Status(receipt));
        string json = await wire.ReadAsStringAsync();
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{" + ambiguous + json[1..], System.Text.Encoding.UTF8, "application/json")
        };
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(
            () => SimpleCandidateEvaluation.ReadStatusResponseAsync(response, default));
    }

    [Fact]
    public void Reviewed_status_and_stop_read_the_same_bounded_exact_status_wire()
    {
        const string relative = "src/PaRuX.App/Views";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        foreach (string file in new[] { "SimpleCandidateEvaluation", "SimpleTrendingEvaluationCohort" })
        {
            string view = File.ReadAllText(Path.Combine(root!.FullName, relative, "ModelHubView." + file + ".cs"));
            Assert.Contains("maximumResponseBytes: SimpleCandidateEvaluation.MaximumStatusResponseBytes", view);
            Assert.Contains("readResponse: SimpleCandidateEvaluation.ReadStatusResponseAsync", view);
        }
    }

    [Theory]
    [InlineData("running")]
    [InlineData("failed")]
    [InlineData("job")]
    [InlineData("candidate")]
    [InlineData("old-suite")]
    [InlineData("profile")]
    [InlineData("future-end")]
    [InlineData("earlier-end")]
    [InlineData("error")]
    [InlineData("unfinished-phase")]
    [InlineData("quality-failed")]
    [InlineData("performance-missing")]
    [InlineData("performance-failed")]
    [InlineData("wrong-workload")]
    [InlineData("old-workload")]
    [InlineData("missing-quality-invocation")]
    [InlineData("empty-quality-invocation")]
    [InlineData("noncanonical-quality-invocation")]
    public void InexactOrUnfinishedResultDoesNotOpenComparison(string change)
    {
        var (_, _, receipt) = Fixture();
        var status = Status(receipt);
        switch (change)
        {
            case "running": status.Status = "Running"; break;
            case "failed": status.Status = "Failed"; break;
            case "job": status.JobId = new('b', 32); break;
            case "candidate": status.CandidateKey = new('b', 64); break;
            case "old-suite": status.QualitySuiteVersion = 3; break;
            case "profile": status.QualityProfileId = CandidateEvaluationScope.CodingDiagnosticProfileId; break;
            case "future-end": status.CompletedUtc = Now.AddHours(1); break;
            case "earlier-end": status.CompletedUtc = Now; break;
            case "error": status.ErrorCode = "summary_persistence_failed"; break;
            case "unfinished-phase": status.Phase = "Performance"; break;
            case "quality-failed": status.QualityStatus = "Failed"; break;
            case "performance-missing": status.PerformanceStatus = null; break;
            case "performance-failed": status.PerformanceStatus = "Unavailable"; break;
            case "wrong-workload": status.PerformanceWorkloadId = "parux.other.performance"; break;
            case "old-workload": status.PerformanceWorkloadVersion--; break;
            case "missing-quality-invocation": status.QualityInvocationId = null; break;
            case "empty-quality-invocation": status.QualityInvocationId = new('0', 32); break;
            case "noncanonical-quality-invocation": status.QualityInvocationId = new('E', 32); break;
        }
        Assert.Null(SimpleEvaluationComparison.Capture(receipt, status, DateTime.UtcNow));
    }

    [Theory]
    [InlineData("catalogue")]
    [InlineData("pin")]
    [InlineData("duplicate")]
    public void ExactEvaluatedFileCannotBeSubstituted(string change)
    {
        var (catalog, rows, receipt) = Fixture();
        if (change == "catalogue") catalog.LastBroadSuccessUtc = Now.AddSeconds(1);
        if (change == "pin")
        {
            var original = rows[receipt.CandidateKey];
            rows[receipt.CandidateKey] = original with { File = original.File with
                { LocalFile = original.File.LocalFile with { LastWriteTimeUtc = Now.AddSeconds(4) } } };
        }
        if (change == "duplicate") catalog.Candidates.Add(catalog.Candidates[0]);
        Assert.Null(SimpleTrendingReview.CaptureEvaluatedFile(catalog, DateTime.UtcNow, Peer,
            receipt.ReviewedCandidate!, rows.GetValueOrDefault));
    }

    [Theory]
    [InlineData("cancel", 0, 0)]
    [InlineData("wrong-shortlist", 0, 0)]
    [InlineData("changed-job", 1, 0)]
    [InlineData("changed-workload", 1, 0)]
    [InlineData("changed-view", 1, 0)]
    [InlineData("changed-job-during-comparison", 2, 1)]
    [InlineData("changed-workload-during-comparison", 2, 1)]
    [InlineData("changed-invocation", 1, 0)]
    [InlineData("changed-invocation-during-comparison", 2, 1)]
    [InlineData("lost-owner-during-final-check", 2, 1)]
    [InlineData("exact", 2, 1)]
    public async Task ConfirmedHandoffRechecksExactCompletedJobAndOnlyComparesItsPinnedFile(
        string condition, int expectedStatusReads, int expectedComparisons)
    {
        var (catalog, rows, receipt) = Fixture();
        var status = Status(receipt);
        var completion = Assert.IsType<SimpleEvaluationComparison>(SimpleEvaluationComparison.Capture(receipt, status, DateTime.UtcNow));
        var review = condition == "wrong-shortlist"
            ? SimpleTrendingReview.Capture(catalog, DateTime.UtcNow, Peer, rows.GetValueOrDefault)
            : SimpleTrendingReview.CaptureEvaluatedFile(catalog, DateTime.UtcNow, Peer,
                completion.File, rows.GetValueOrDefault);
        Assert.NotNull(review);
        int reads = 0, comparisons = 0;
        bool owns = true;
        string? result = await completion.CompareAsync(condition != "cancel", review, () => owns, _ =>
        {
            reads++;
            if (condition == "changed-job") status.CompletedUtc = Now.AddSeconds(8);
            if (condition == "changed-workload") status.PerformanceWorkloadVersion--;
            if (condition == "changed-invocation" || condition == "changed-invocation-during-comparison" && reads == 2)
                status.QualityInvocationId = new('f', 32);
            // Round-trip the same summary shape used by the persisted/API receipt.
            status = System.Text.Json.JsonSerializer.Deserialize<CandidateEvaluationJobStatus>(
                System.Text.Json.JsonSerializer.Serialize(status))!;
            if (condition == "changed-view" || condition == "lost-owner-during-final-check" && reads == 2)
                owns = false;
            return Task.FromResult(status);
        }, (requests, _) =>
        {
            comparisons++;
            var request = Assert.Single(requests);
            Assert.Equal("a.gguf", request.ManagedFileName);
            Assert.Equal(receipt.CandidateKey, request.ReviewedPublisherSha256);
            Assert.Equal(256L, request.ReviewedPublisherSizeBytes);
            if (condition == "changed-job-during-comparison") status.CompletedUtc = Now.AddSeconds(8);
            if (condition == "changed-workload-during-comparison") status.PerformanceWorkloadVersion--;
            return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs",
                [], null, null, null, null));
        }, false, default);
        Assert.Equal(expectedStatusReads, reads);
        Assert.Equal(expectedComparisons, comparisons);
        if (condition == "exact") Assert.Contains("No winner", result);
        else Assert.Null(result);
    }

    [Theory]
    [InlineData("exact deadline", true)]
    [InlineData("expires during final receipt", false)]
    [InlineData("clock regresses during final receipt", false)]
    public async Task Positive_comparison_only_displays_while_original_evidence_is_current(string timing, bool visible)
    {
        var (catalog, rows, receipt) = Fixture();
        var status = Status(receipt);
        // Keep the injected comparison clock independent of the test runner.
        var verified = new DateTimeOffset(Now.AddMinutes(1));
        DateTime clock = verified.UtcDateTime.AddSeconds(119);
        var completion = Assert.IsType<SimpleEvaluationComparison>(SimpleEvaluationComparison.Capture(receipt, status, clock));
        var review = Assert.IsType<SimpleTrendingReview>(SimpleTrendingReview.CaptureEvaluatedFile(
            catalog, clock, Peer, completion.File, rows.GetValueOrDefault));
        var result = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [new(receipt.CandidateKey, false, 32, verified, true)
                { ReviewedPublisherPin = new(receipt.CandidateKey, 256) },
                new(new string('f', 64), true, 20, verified, false)],
            verified, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, receipt.CandidateKey);

        int reads = 0, comparisons = 0;
        var summary = await completion.CompareAsync(true, review, () => true, _ =>
        {
            if (++reads == 2)
                clock = timing switch
                {
                    "expires during final receipt" => verified.UtcDateTime.AddMinutes(2).AddTicks(1),
                    "clock regresses during final receipt" => verified.UtcDateTime.AddSeconds(118),
                    _ => verified.UtcDateTime.AddMinutes(2)
                };
            return Task.FromResult(status);
        }, (_, _) =>
        {
            comparisons++;
            return Task.FromResult(result);
        }, false, default, () => clock);

        Assert.Equal(2, reads);
        Assert.Equal(1, comparisons);
        if (visible) Assert.Contains("Eligible for human review only.", summary);
        else Assert.Null(summary);
    }

    [Theory]
    [InlineData("connection", "read-only")]
    [InlineData("response-ended", "read-only")]
    [InlineData("timeout", "read-only")]
    [InlineData("success", "live")]
    [InlineData("changed-times", "none")]
    [InlineData("different-status", "none")]
    [InlineData("lost-owner", "none")]
    [InlineData("changed-file", "none")]
    [InlineData("retired-file-before", "none")]
    [InlineData("different-receipt", "none")]
    [InlineData("none-saved", "none")]
    [InlineData("closed", "none")]
    [InlineData("http-404", "throws")]
    [InlineData("malformed", "throws")]
    public async Task InconclusiveRecheckCanKeepOnlyAnExactPreviouslyObservedReadOnlyPointer(string mode, string expected)
    {
        var (_, _, receipt) = Fixture();
        var previous = SimpleEvaluationComparison.Capture(receipt, Status(receipt), DateTime.UtcNow);
        Assert.NotNull(previous);
        if (mode == "different-receipt") receipt = receipt with { JobId = new string('7', 32) };
        using var visit = new CancellationTokenSource();
        bool owner = true;
        bool exactFile = mode != "retired-file-before";
        Task<CandidateEvaluationJobStatus> Read(CancellationToken ct)
        {
            Assert.Equal(visit.Token, ct);
            var status = Status(receipt);
            if (mode == "success") return Task.FromResult(status);
            if (mode == "changed-times")
            {
                status.CompletedUtc = Now.AddSeconds(3);
                return Task.FromResult(status);
            }
            if (mode == "different-status")
            {
                status.Status = "Failed";
                return Task.FromResult(status);
            }
            if (mode == "lost-owner") owner = false;
            if (mode == "changed-file") exactFile = false;
            if (mode == "retired-file-before") exactFile = true;
            if (mode == "closed") { visit.Cancel(); return Task.FromCanceled<CandidateEvaluationJobStatus>(ct); }
            if (mode == "timeout") throw new OperationCanceledException("inert timeout");
            if (mode == "http-404") throw new System.Net.Http.HttpRequestException("definitive",
                null, System.Net.HttpStatusCode.NotFound);
            if (mode == "malformed") throw new System.Text.Json.JsonException();
            throw new System.Net.Http.HttpRequestException(mode == "response-ended"
                ? System.Net.Http.HttpRequestError.ResponseEnded : System.Net.Http.HttpRequestError.ConnectionError, null);
        }
        Task<SimpleEvaluationComparison.StatusRead> Check() => SimpleEvaluationComparison.ReadStatusAsync(
            receipt, mode == "none-saved" ? null : previous, Read, () => owner, _ => exactFile, () => DateTime.UtcNow, visit.Token);
        if (expected == "throws")
        {
            await Assert.ThrowsAnyAsync<Exception>(Check);
            return;
        }
        if (mode == "closed")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Check);
            return; // The UI's existing close/cancellation fence discards any publication.
        }
        var result = await Check();
        Assert.Equal(expected == "none" ? null : previous, result.Comparison);
        Assert.Equal(expected == "read-only", result.ReadOnly);
        if (result.ReadOnly) { Assert.Same(previous, result.Comparison); Assert.Null(result.Status); }
    }

}
