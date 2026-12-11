using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaJobReceiptPolicyTests
{
    private const string Exact = "91237f0556aa4c018c117b2a8056e4ab";
    private const string Foreign = "73401f93292b450faccdbba69ee6bd1c";

    [Theory]
    [InlineData(Exact, "video", Exact, "video", true)]
    [InlineData(Exact, "video", Exact, null, true)]
    [InlineData(Exact, "image", Exact, "video", false)]
    [InlineData(Exact, "video", Foreign, "video", false)]
    [InlineData(Foreign, "video", Exact, "video", false)]
    [InlineData("91237F0556AA4C018C117B2A8056E4AB", "video", "91237F0556AA4C018C117B2A8056E4AB", "video", false)]
    [InlineData("00000000000000000000000000000000", "video", "00000000000000000000000000000000", "video", false)]
    [InlineData(Exact, "Video", Exact, null, false)]
    [InlineData(Exact, "unknown", Exact, null, false)]
    [InlineData(Exact, "", Exact, null, false)]
    [InlineData("../job", "video", "../job", "video", false)]
    public void A_receipt_must_match_the_exact_job_and_known_type(
        string receivedId, string receivedType, string expectedId, string? expectedType, bool accepts) =>
        Assert.Equal(accepts, MediaJobReceiptPolicy.Matches(
            new MediaJobStatus { Id = receivedId, Type = receivedType }, expectedId, expectedType));

    [Fact]
    public void A_missing_response_cannot_confirm_a_job() =>
        Assert.False(MediaJobReceiptPolicy.Matches(null, Exact, "video"));

    [Fact]
    public void Workspace_attribution_comes_only_from_the_correlated_terminal_receipt()
    {
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MediaJobClient.cs"));
        Assert.Contains("var (asset, jobProvenance) = await RunWithCompanionConsentAsync", view);
        Assert.DoesNotContain("if (job.Provenance != null) jobProvenance", view);
        Assert.DoesNotContain("asset.FileName : Path.GetFileName(path)", view);
        int provenance = client.IndexOf("return (asset, status.Provenance);", StringComparison.Ordinal);
        int completed = client.LastIndexOf("if (status.Status == \"completed\")", provenance, StringComparison.Ordinal);
        int exact = client.LastIndexOf("MediaJobReceiptPolicy.Matches(status, jobId, expectedType)", completed, StringComparison.Ordinal);
        Assert.True(exact >= 0 && exact < completed && completed < provenance);
    }
}
