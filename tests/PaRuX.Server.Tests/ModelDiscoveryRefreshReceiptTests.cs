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
