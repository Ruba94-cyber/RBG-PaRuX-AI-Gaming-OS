using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedRunControlTransportTests
{
    [Theory]
    [InlineData(true, true, 204, true, 0, true, 1)]
    [InlineData(false, true, 204, true, 0, false, 0)]
    [InlineData(true, false, 204, true, 0, false, 1)]
    [InlineData(true, true, 200, true, 0, false, 1)]
    [InlineData(true, true, 409, true, 0, false, 1)]
    [InlineData(true, true, 204, false, 0, false, 1)]
    [InlineData(true, true, 204, true, 1, false, 1)]
    public async Task OnlyCurrentNonCacheableEmpty204AcknowledgesAnExactAttempt(bool initial, bool final, int status,
        bool noStore, int bytes, bool accepted, int calls)
    {
        bool owns = initial;
        var handler = new InertHandler(() =>
        {
            owns = final;
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(new byte[bytes]) };
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = noStore };
            return response;
        });
        using var client = new HttpClient(handler);
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/fixture");
        var result = ReviewedRunControlTransport.SendAsync(client, message, () => owns, default);
        if (accepted) await result;
        else await Assert.ThrowsAsync<LocalAiException>(async () => await result);
        Assert.Equal(calls, handler.Calls);
    }

    [Theory]
    [InlineData("runControlReview", "registration", false, true)]
    [InlineData("RunControlReview", "registration", false, false)]
    [InlineData("runControlReview", "Registration", false, false)]
    [InlineData("runControlReview", "registration", true, false)]
    public void OnlyCanonicalRunControlProofIsAccepted(string outer, string registration, bool duplicate, bool expected)
    {
        string fingerprint = new('a', 64);
        string extra = duplicate ? $",\"registration\":\"{fingerprint}\"" : "";
        using var parsed = JsonDocument.Parse(
            $"{{\"{outer}\":{{\"{registration}\":\"{fingerprint}\",\"stateStamp\":\"{fingerprint}\"{extra}}}}}");
        Assert.Equal(expected, ReviewedRunControlTransport.ReadProof(parsed.RootElement) is not null);
    }

    [Theory]
    [InlineData("running", "controlRevision", "956c0512-a1a2-42d2-ac2d-523bac36e47a", false, true)]
    [InlineData("done", "controlRevision", "956c0512-a1a2-42d2-ac2d-523bac36e47a", false, false)]
    [InlineData("running", "ControlRevision", "956c0512-a1a2-42d2-ac2d-523bac36e47a", false, false)]
    [InlineData("running", "controlRevision", "956c0512-a1a2-42d2-ac2d-523bac36e47a", true, false)]
    [InlineData("running", "controlRevision", "00000000-0000-0000-0000-000000000000", false, false)]
    public void WholeReembeddingProofRequiresCanonicalCurrentGeneration(string state, string name, string token,
        bool duplicate, bool expected)
    {
        string extra = duplicate ? $",\"ControlRevision\":\"{token}\"" : "";
        using var parsed = JsonDocument.Parse($"{{\"reembed\":{{\"state\":\"{state}\",\"{name}\":\"{token}\"{extra}}}}}");
        Assert.Equal(expected, ReviewedRunControlTransport.ReadReembedRevision(parsed.RootElement).HasValue);
    }

    private sealed class InertHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(respond());
        }
    }
}
