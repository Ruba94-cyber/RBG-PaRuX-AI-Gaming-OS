using System.Net;
using System.Net.Http.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryRefreshReceiptTests
{
    [Theory]
    [InlineData(429, "cooldown")]
    [InlineData(503, "failed")]
    [InlineData(200, "refreshed")]
    [InlineData(200, "offline")]
    [InlineData(200, "cancelled_internet_off")]
    [InlineData(200, "skipped")]
    public async Task Maps_the_existing_broad_refresh_transport_contract(int status, string outcome)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(new ModelDiscoveryRefreshResult
            {
                Outcome = outcome, ErrorCode = outcome == "failed" ? "observation_clock_unconfirmed" : null,
                ReasonCode = outcome == "skipped" ? "gaming_active" : null
            })
        };
        var receipt = await ModelDiscoveryRefreshReceipt.ReadAsync(response, default);
        Assert.Equal(outcome, receipt.Outcome);
        if (outcome == "failed") Assert.Equal("observation_clock_unconfirmed", receipt.ErrorCode);
        if (outcome == "skipped") Assert.Equal("gaming_active", receipt.ReasonCode);
    }

    [Theory]
    [InlineData(429, "refreshed", false)]
    [InlineData(503, "refreshed", false)]
    [InlineData(200, "cooldown", false)]
    [InlineData(200, "failed", false)]
    [InlineData(409, "refreshed", false)]
    [InlineData(429, "cooldown", true)]
    [InlineData(503, "failed", true)]
    public async Task Contradictory_or_unadmitted_responses_are_not_a_confirmed_refresh(
        int status, string outcome, bool claimsFreshObservation)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(new ModelDiscoveryRefreshResult
            {
                Outcome = outcome, ObservedUtc = claimsFreshObservation ? DateTime.UtcNow : null
            })
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => ModelDiscoveryRefreshReceipt.ReadAsync(response, default));
    }

    [Fact]
    public void Broad_request_has_a_dedicated_bounded_control_plane_budget()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ModelDownloadClient.cs"));
        string server = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "ModelDiscoveryService.cs"));
        string controlPlane = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Contracts", "PaRuXControlPlaneHttpClient.cs"));
        Assert.Contains("new CancellationTokenSource(TimeSpan.FromSeconds(60))", server);
        Assert.Contains("Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(30))", client);
        Assert.Contains("CreateControlPlaneClient(TimeSpan.FromSeconds(70))", client);
        Assert.Contains("client.MaxResponseContentBufferSize = ModelDiscoveryRefreshReceipt.MaximumResponseBytes", client);
        Assert.Contains("AllowAutoRedirect = false", controlPlane);
        Assert.Contains("UseProxy = false", controlPlane);
        int start = client.IndexOf("public async Task<ModelDiscoveryRefreshResult> RefreshDiscoveryAsync", StringComparison.Ordinal);
        int end = client.IndexOf("public async Task<ModelDiscoveryRefreshResult> RefreshExplicitDiscoveryAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string broad = client[start..end];
        Assert.Contains("BroadDiscoveryHttp.SendAsync(request, ct)", broad);
        Assert.DoesNotContain("await Http.SendAsync(request, ct)", broad);
    }

    [Fact]
    public async Task Already_buffered_oversize_receipt_is_not_admitted()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"outcome\":\"refreshed\",\"message\":\"" + new string('a', 16_384) + "\"}")
        };
        await response.Content.LoadIntoBufferAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => ModelDiscoveryRefreshReceipt.ReadAsync(response, default));
    }
}
