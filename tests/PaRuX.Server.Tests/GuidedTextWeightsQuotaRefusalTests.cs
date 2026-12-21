using System.Net;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedTextWeightsQuotaRefusalTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly Guid Request = Guid.Parse("245aed48-f2d3-470d-93f7-211840724020");

    [Fact]
    public void The_shared_quota_sample_rejects_only_the_exact_guided_request_before_dispatch()
    {
        ModelDownloadService.RequirePlanStorageBudget(new AiStorageBudgetStatus { WithinBudget = true },
            48, exactGuidedText: true, Revision);
        var refused = new AiStorageBudgetStatus { WithinBudget = false, UsedBytes = AiStorageBudget.LimitBytes - 47 };
        var typed = Assert.Throws<GuidedTextWeightsQuotaExceededException>(() =>
            ModelDownloadService.RequirePlanStorageBudget(refused, 48, exactGuidedText: true, Revision));
        Assert.Equal(Revision, typed.Revision);
        Assert.Throws<InvalidOperationException>(() =>
            ModelDownloadService.RequirePlanStorageBudget(refused, 48, exactGuidedText: false, Revision));
        Assert.Throws<InvalidOperationException>(() =>
            ModelDownloadService.RequirePlanStorageBudget(refused, 48, exactGuidedText: true, null));
        Assert.Throws<InvalidOperationException>(() =>
            ModelDownloadService.RequirePlanStorageBudget(refused, 48, exactGuidedText: true, Revision.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("other-request", false)]
    [InlineData("other-revision", false)]
    [InlineData("other-code", false)]
    [InlineData("unscoped", false)]
    public async Task Only_the_exact_nonce_and_revision_constitute_a_confirmed_refusal(string fixture, bool expected)
    {
        using var response = Reply(Json(fixture));
        Guid admitted = fixture == "unscoped" ? Guid.Empty : Request;
        Assert.Equal(expected, await CandidateManualChatReview.ReadGuidedQuotaRefusalAsync(response, Revision,
            admitted, CancellationToken.None));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("generic")]
    [InlineData("wrong-status")]
    [InlineData("wrong-type")]
    [InlineData("duplicate")]
    [InlineData("truncated")]
    [InlineData("incomplete")]
    [InlineData("unknown-field")]
    [InlineData("ambiguous-length")]
    [InlineData("partial-range")]
    [InlineData("oversized")]
    public async Task Unframed_legacy_and_ambiguous_refusals_do_not_confirm_no_queue(string fixture)
    {
        string json = Json("exact");
        HttpStatusCode status = fixture switch
        {
            "legacy" => HttpStatusCode.Conflict,
            "wrong-status" => HttpStatusCode.OK,
            _ => HttpStatusCode.UnprocessableEntity,
        };
        string body = fixture switch
        {
            "legacy" or "generic" => """{"error":"quota exceeded"}""",
            "duplicate" => json[..^1] + ",\"code\":\"quota_exceeded\"}",
            "unknown-field" => json[..^1] + ",\"status\":\"queued\"}",
            "truncated" => json[..^1],
            "incomplete" => """{"code":"quota_exceeded"}""",
            "oversized" => json + new string(' ', 512),
            _ => json,
        };
        using var response = Reply(body, status, fixture == "wrong-type" ? "text/plain" : "application/json");
        if (fixture == "ambiguous-length")
            response.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(body) + 1;
        if (fixture == "partial-range")
            response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-5/7");
        Exception? error = await Record.ExceptionAsync(() =>
            CandidateManualChatReview.ReadGuidedQuotaRefusalAsync(response, Revision, Request, CancellationToken.None));
        Assert.True(error is InvalidDataException or System.Text.Json.JsonException);
    }

    [Fact]
    public async Task Cancellation_cannot_publish_the_refusal()
    {
        using var response = Reply(Json("exact"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CandidateManualChatReview.ReadGuidedQuotaRefusalAsync(
            response, Revision, Request, new CancellationToken(canceled: true)));
    }

    private static string Json(string fixture) => System.Text.Json.JsonSerializer.Serialize(new GuidedTextWeightsQuotaRefusal(
        fixture == "other-code" ? "disk_full" : GuidedTextWeightsQuotaRefusal.QuotaExceeded,
        fixture == "other-revision" ? new string('b', 40) : Revision,
        fixture == "other-request" ? Guid.Parse("1800fcb7-252f-4818-b95b-997a09ff95af") : Request),
        System.Text.Json.JsonSerializerOptions.Web);

    private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.UnprocessableEntity,
        string contentType = "application/json") => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, contentType),
    };
}
