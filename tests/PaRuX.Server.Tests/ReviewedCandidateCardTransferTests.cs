using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedCandidateCardTransferTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
    private static ModelDiscoveryCandidate Candidate() => new()
    {
        Key = new('a', 64), RepoId = "fixture/reference", Revision = new('b', 40),
        RepoFilePath = "weight/model.gguf", PinnedUrl = "https://huggingface.co/fixture", DeclaredLicense = "custom-fixture",
        DeclaredSha256 = new('c', 64), DeclaredSizeBytes = 128, LastSeenUtc = Now
    };

    [Theory]
    [InlineData("stable", true)]
    [InlineData("retired-row", false)]
    [InlineData("duplicated-row", false)]
    [InlineData("missing-pin", false)]
    [InlineData("publisher-corrected-digest", false)]
    [InlineData("publisher-corrected-size", false)]
    [InlineData("license-changed", false)]
    [InlineData("exact-observation-retired", false)]
    [InlineData("source-changed", false)]
    [InlineData("access-changed", false)]
    public void Whole_file_review_cannot_rebind_after_opening(string scenario, bool same)
    {
        var row = Candidate();
        var catalog = new ModelDiscoveryCatalog { LastSuccessUtc = Now, Candidates = [row] };
        var frozen = Assert.IsType<ReviewedCandidateCardTransfer>(
            ReviewedCandidateCardTransfer.Capture(catalog, row, "model.gguf", Now));
        switch (scenario)
        {
            case "retired-row": catalog.Candidates = [Candidate()]; break;
            case "duplicated-row": catalog.Candidates.Add(Candidate()); break;
            case "missing-pin": row.DeclaredSha256 = null; break;
            case "publisher-corrected-digest": row.DeclaredSha256 = new('d', 64); break;
            case "publisher-corrected-size": row.DeclaredSizeBytes = 129; break;
            case "license-changed": row.DeclaredLicense = "MIT"; break;
            case "exact-observation-retired": row.LastSeenUtc = Now.AddSeconds(-1); break;
            case "source-changed": row.PinnedUrl += "/changed"; break;
            case "access-changed": row.PublicUngatedVerified = true; break;
        }
        Assert.Equal(same, frozen == ReviewedCandidateCardTransfer.Capture(catalog, row, "model.gguf", Now));
        Assert.Equal("custom-fixture", frozen.File.PublisherLicense);
    }

    [Theory]
    [InlineData("queued", "queued")]
    [InlineData("already-verified", "completed")]
    [InlineData("paused", "paused")]
    [InlineData("failed-without-digest", "failed")]
    [InlineData("cancelled", "cancelled")]
    [InlineData("queued-without-digest", null)]
    [InlineData("alternate-digest", null)]
    [InlineData("alternate-size", null)]
    [InlineData("alternate-revision", null)]
    [InlineData("empty-id", null)]
    [InlineData("contradictory-complete", null)]
    public void Exact_receipt_distinguishes_admitted_work_from_a_refusal_or_wrong_file(string scenario, string? expected)
    {
        var row = Candidate();
        var review = Assert.IsType<ReviewedCandidateCardTransfer>(ReviewedCandidateCardTransfer.Capture(
            new ModelDiscoveryCatalog { LastSuccessUtc = Now, Candidates = [row] }, row, "model.gguf", Now));
        var receipt = new ModelDownloadStatus
        {
            Id = new string('3', 32), FileName = "model.gguf", Revision = row.Revision, Status = "queued",
            TotalBytes = 128, Sha256 = row.DeclaredSha256
        };
        switch (scenario)
        {
            case "already-verified": receipt.Status = "completed"; receipt.VerificationStatus = "verified"; receipt.BytesDownloaded = 128; break;
            case "paused": receipt.Status = "paused"; break;
            case "failed-without-digest": receipt.Status = "failed"; receipt.Sha256 = null; break;
            case "cancelled": receipt.Status = "cancelled"; break;
            case "queued-without-digest": receipt.Sha256 = null; break;
            case "alternate-digest": receipt.Sha256 = new('d', 64); break;
            case "alternate-size": receipt.TotalBytes = 100; break;
            case "alternate-revision": receipt.Revision = new('d', 40); break;
            case "empty-id": receipt.Id = Guid.Empty.ToString("N"); break;
            case "contradictory-complete": receipt.Status = "completed"; receipt.VerificationStatus = "verified"; receipt.BytesDownloaded = 127; break;
        }
        Assert.Equal(expected, review.ReadReceipt(receipt));
    }

    [Theory]
    [InlineData("canonical", true)]
    [InlineData("partial", false)]
    [InlineData("range", false)]
    [InlineData("wrong-length", false)]
    [InlineData("missing-status", false)]
    [InlineData("duplicate-status", false)]
    [InlineData("aliased-status", false)]
    [InlineData("string-number", false)]
    public async Task Attested_transfer_body_must_be_whole_and_canonical(string scenario, bool accepted)
    {
        var status = new ModelDownloadStatus
        {
            Id = new string('3', 32), FileName = "model.gguf", Revision = new('b', 40),
            Status = "queued", TotalBytes = 128, Sha256 = new('c', 64)
        };
        string body = JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (scenario == "missing-status") body = body.Replace("\"status\":\"queued\",", "", StringComparison.Ordinal);
        if (scenario == "duplicate-status") body = body.Insert(1, "\"status\":\"failed\",");
        if (scenario == "aliased-status") body = body.Insert(1, "\"Status\":\"failed\",");
        if (scenario == "string-number") body = body.Replace("\"totalBytes\":128", "\"totalBytes\":\"128\"", StringComparison.Ordinal);
        using var response = new HttpResponseMessage(scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (scenario == "range") response.Content.Headers.ContentRange = new(0, body.Length - 1, body.Length * 2);
        if (scenario == "wrong-length") response.Content.Headers.ContentLength = body.Length - 1;
        if (accepted)
            Assert.Equal(status.Id, (await ReviewedCandidateCardTransfer.ReadReplyAsync(response, default)).Id);
        else
            Assert.NotNull(await Record.ExceptionAsync(() => ReviewedCandidateCardTransfer.ReadReplyAsync(response, default)));
    }
}
