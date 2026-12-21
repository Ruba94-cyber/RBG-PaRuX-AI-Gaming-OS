using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CommandCenterTaskReceiptWireTests
{
    private const string TaskId = "a4fee8d3d0f14444ba24f85bb85d25be";
    private static readonly Guid Run = new("42eec96b-821b-49b6-915a-ef2038ac170a");
    private const string PrivateGoal = "synthetic-goal-should-not-be-projected";
    private const string PrivateScope = "synthetic-receipt-private";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Current_task_contract_preserves_exact_receipt_without_projecting_unrelated_data()
    {
        using var response = Whole(Serialize(PrivateScope));
        var projected = await CommandCenterTaskReceipt.ReadAsync(response, TaskId, default);
        Assert.Equal(TaskId, projected.Id);
        Assert.Equal(Run, projected.ComputerUseRunId);
        Assert.Equal(ComputerUseReceiptObservation.Fingerprint(PrivateScope), projected.ResultFingerprint);
        Assert.NotEmpty(projected.ToString());
        Assert.DoesNotContain(PrivateGoal, projected.ToString());
        Assert.DoesNotContain(PrivateScope, projected.ToString());
        Assert.DoesNotContain(TaskId, projected.ToString());
        Assert.Null(typeof(CommandCenterTaskReceipt).GetProperty("Goal"));
        Assert.Null(typeof(CommandCenterTaskReceipt).GetProperty("DelegatedContext"));
    }

    [Fact]
    public async Task A_legacy_full_task_is_never_an_observation_even_if_a_run_was_saved()
    {
        using var response = Whole(JsonSerializer.Serialize(FixtureTask(PrivateScope), Wire));
        await Assert.ThrowsAsync<LocalAiException>(() => CommandCenterTaskReceipt.ReadAsync(response, TaskId, default));
    }

    [Theory]
    [InlineData("\"status\":\"completed\"", "\"status\":\"failed\",\"status\":\"completed\"")]
    [InlineData("\"role\":\"computer-use\"", "\"Role\":\"computer-use\"")]
    [InlineData("\"verificationStatus\":\"pass\"", "\"VerificationStatus\":\"pass\"")]
    [InlineData("\"verificationStatus\":\"pass\",", "")]
    [InlineData("\"verificationStatus\":\"pass\"", "\"verificationStatus\":true")]
    [InlineData("\"verificationStatus\":\"pass\"", "\"verificationStatus\":\"invented-verdict\"")]
    [InlineData("\"resultFingerprint\"", "\"ResultFingerprint\"")]
    [InlineData("\"resultFingerprint\"", "\"unexpected\":\"private\",\"resultFingerprint\"")]
    [InlineData("\"resultFingerprint\"", "\"resultFingerprint\":\"old\",\"resultFingerprint\"")]
    [InlineData("\"computerUseRunId\"", "\"ComputerUseRunId\"")]
    [InlineData("42eec96b-821b-49b6-915a-ef2038ac170a", "42eec96b821b49b6915aef2038ac170a")]
    [InlineData("42eec96b-821b-49b6-915a-ef2038ac170a", "42EEC96B-821B-49B6-915A-EF2038AC170A")]
    [InlineData(TaskId, "a4fee8d3d0f14444ba24f85bb85d25bf")]
    public async Task Ambiguous_or_different_task_projection_is_not_evidence(string original, string replacement)
    {
        string payload = Serialize(PrivateScope);
        Assert.Contains(original, payload);
        using var response = Whole(payload.Replace(original, replacement, StringComparison.Ordinal));
        var exception = await Assert.ThrowsAsync<LocalAiException>(() => CommandCenterTaskReceipt.ReadAsync(response, TaskId, default));
        Assert.Equal(CommandCenterTaskReceipt.UnavailableMessage, exception.Message);
        Assert.DoesNotContain(PrivateScope, exception.ToString());
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("range")]
    [InlineData("encoding")]
    [InlineData("length")]
    [InlineData("missing-no-store")]
    [InlineData("invalid-fingerprint")]
    [InlineData("oversized-body")]
    [InlineData("not-json")]
    [InlineData("trailing")]
    public async Task A_valid_looking_selected_receipt_cannot_override_the_whole_response_bound(string edge)
    {
        string payload = edge == "invalid-fingerprint"
            ? Serialize(PrivateScope).Replace(ComputerUseReceiptObservation.Fingerprint(PrivateScope)!, new string('G', 64))
            : Serialize(PrivateScope);
        if (edge == "oversized-body") payload += new string(' ', CommandCenterTaskReceipt.MaximumResponseBytes);
        if (edge == "trailing") payload += "{}";
        using var response = Whole(payload);
        if (edge == "missing-no-store") response.Headers.CacheControl = null;
        if (edge == "partial") response.StatusCode = HttpStatusCode.PartialContent;
        if (edge == "range") response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-2/5");
        if (edge == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
        if (edge == "length") response.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(payload) + 1;
        if (edge == "not-json") response.Content.Headers.ContentType = new("text/plain");
        await Assert.ThrowsAsync<LocalAiException>(() => CommandCenterTaskReceipt.ReadAsync(response, TaskId, default));
    }

    [Theory]
    [InlineData("none", 2, 1, true)]
    [InlineData("before", 1, 0, false)]
    [InlineData("after", 2, 1, false)]
    public async Task Before_and_after_the_existing_check_only_complete_wire_evidence_can_publish(
        string malformedAt, int readsExpected, int checksExpected, bool verified)
    {
        string signedSummary = JsonSerializer.Serialize(new
        {
            guiRunReceipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle: true),
            guiRunAttestation = new { schemaVersion = 1, runId = Run.ToString("N"),
                recordedUnixSeconds = 1, signature = new string('A', 88) }
        }, Wire);
        var task = FixtureTask(signedSummary);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(task));
        int reads = 0, checks = 0;

        var result = await review.CheckAsync(async id =>
        {
            reads++;
            string data = Serialize(signedSummary);
            if ((reads == 1 && malformedAt == "before") || (reads == 2 && malformedAt == "after"))
                data = data.Replace("\"verificationStatus\":\"pass\"", "\"VerificationStatus\":\"pass\"", StringComparison.Ordinal);
            using var response = Whole(data);
            return await CommandCenterTaskReceipt.ReadAsync(response, id, default);
        }, (_, _, _) => throw new InvalidOperationException("The selected historical summary has no action set."),
            () => true, verifySummary: (id, run, body) =>
            {
                Assert.Equal(TaskId, id);
                Assert.Equal(Run, run);
                Assert.Equal(signedSummary, body);
                checks++;
                return Task.FromResult(true); // Established verifier is not exercised by this wire test.
            });
        Assert.Equal(verified ? CommandCenterDispatchReviewState.Verified : CommandCenterDispatchReviewState.Unavailable, result.State);
        Assert.Equal(readsExpected, reads);
        Assert.Equal(checksExpected, checks);
        Assert.Null(result.Dispatches);
        Assert.Equal(verified, review.BuildVerifiedTaskLine(result) is not null);
    }

    private static HttpResponseMessage Whole(string payload)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        response.Headers.CacheControl = new() { NoStore = true };
        return response;
    }

    private static string Serialize(string receipt) => JsonSerializer.Serialize(new
    {
        id = TaskId, role = "computer-use", status = AgentTaskStatus.Completed, verificationStatus = "pass",
        computerUseRunId = Run, resultFingerprint = ComputerUseReceiptObservation.Fingerprint(receipt)
    }, Wire);

    private static AgentTaskDto FixtureTask(string receipt) => new()
    {
        Id = TaskId, Role = "computer-use", Status = AgentTaskStatus.Completed, Goal = PrivateGoal,
        VerificationStatus = "pass", ResultJson = receipt, ComputerUseRunId = Run,
        CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch, DelegatedContext = PrivateGoal
    };
}
