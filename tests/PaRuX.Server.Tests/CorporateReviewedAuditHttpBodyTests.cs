using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateReviewedAuditHttpBodyTests
{
    private const string Latest = """{"verification":{"intact":true,"checkpointed":true},"recent":[]}""";
    private const string Earlier = """{"rows":[],"next":null}""";
    private const int Limit = 1024;

    private static HttpResponseMessage Reply(string json, string type = "application/json") =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, type) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Current_contracts_accept_whole_json_with_or_without_a_declared_length(bool declared)
    {
        using var latest = Reply(Latest);
        using var earlier = Reply(Earlier);
        if (declared)
        {
            latest.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(Latest);
            earlier.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(Earlier);
        }

        Assert.True((await ReviewedAuditHttpBody.ReadAsync<AuditReviewedSnapshot>(latest, Limit, default)).Verification.Intact);
        Assert.Empty((await ReviewedAuditHttpBody.ReadAsync<AuditVerifiedHistoryPage>(earlier, Limit, default)).Rows);
    }

    [Theory]
    [InlineData("Content-Range", "bytes 0-22/100")]
    [InlineData("Content-Range", "unparseable")]
    [InlineData("Content-Length", "0")]
    [InlineData("Content-Length", "22")]
    [InlineData("Content-Length", "24")]
    [InlineData("Content-Length", "+23")]
    [InlineData("Content-Length", "23, 23")]
    [InlineData("Content-Length", "2048")]
    public async Task Earlier_json_cannot_confirm_the_page_if_http_framing_is_contradictory(string header, string value)
    {
        using var response = Reply(Earlier);
        Assert.True(response.Content.Headers.TryAddWithoutValidation(header, value));
        await Assert.ThrowsAsync<LocalAiException>(() =>
            ReviewedAuditHttpBody.ReadAsync<AuditVerifiedHistoryPage>(response, Limit, default));
    }

    [Fact]
    public async Task Wrong_media_type_cannot_confirm_the_latest_checkpoint_even_if_its_body_is_json()
    {
        using var response = Reply(Latest, "text/plain");
        await Assert.ThrowsAsync<LocalAiException>(() =>
            ReviewedAuditHttpBody.ReadAsync<AuditReviewedSnapshot>(response, Limit, default));
    }

    [Fact]
    public async Task Actual_body_bound_applies_when_no_length_is_declared()
    {
        using var response = Reply(Latest + new string(' ', Limit));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            ReviewedAuditHttpBody.ReadAsync<AuditReviewedSnapshot>(response, Limit, default));
    }

    [Theory]
    [InlineData("""{"rows":[],"rows":[],"next":null}""")]
    [InlineData("""{"Rows":[],"next":null}""")]
    public async Task Noncanonical_required_fields_still_cannot_confirm_an_earlier_page(string body)
    {
        using var response = Reply(body);
        await Assert.ThrowsAsync<JsonException>(() =>
            ReviewedAuditHttpBody.ReadAsync<AuditVerifiedHistoryPage>(response, Limit, default));
    }

    [Fact]
    public async Task Owner_cancellation_stays_cancellation()
    {
        using var response = Reply(Latest);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReviewedAuditHttpBody.ReadAsync<AuditReviewedSnapshot>(response, Limit, new CancellationToken(true)));
    }
}
