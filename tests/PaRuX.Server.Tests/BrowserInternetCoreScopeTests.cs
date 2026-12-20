using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserInternetCoreScopeTests
{
    private static readonly WorkflowQueueIdentity Before = new(new Uri("http://127.0.0.1:7654"), "fixture",
        100, 1, 1, "fixture-image", "fixture-bootstrap");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Current_scope_preserves_the_explicit_policy_without_inference(bool enabled)
    {
        int calls = 0;
        var scope = await BrowserInternetCoreScope.CaptureAsync(() => Before, (peer, _) =>
        {
            Assert.Equal(Before, peer);
            calls++;
            return Task.FromResult(enabled);
        }, default);
        Assert.Equal(Before, scope.Peer);
        Assert.Equal(enabled, scope.Enabled);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Absent_scope_cannot_send_a_policy_read()
    {
        int calls = 0;
        await Assert.ThrowsAsync<LocalAiException>(() => BrowserInternetCoreScope.CaptureAsync(() => null, (_, _) =>
        {
            calls++;
            return Task.FromResult(true);
        }, default));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_endpoint_replacement_never_authorizes_an_inherited_online_read(bool replacedAfterAdmission)
    {
        var replacement = Before with { BootstrapUtcTicks = 2, ProcessStartUtcTicks = 2 };
        var current = replacedAfterAdmission ? Before : replacement;
        int calls = 0;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> admitted = BrowserInternetCoreScope.ReadAsync(Before, () => current, (peer, _) =>
        {
            Assert.Equal(Before, peer);
            calls++;
            return completion.Task;
        }, default);
        current = replacement;
        completion.SetResult(true);
        await Assert.ThrowsAsync<LocalAiException>(() => admitted);
        Assert.Equal(replacedAfterAdmission ? 1 : 0, calls);
    }

    [Fact]
    public async Task Unavailable_read_returns_only_fixed_guidance()
    {
        var refused = await Assert.ThrowsAsync<LocalAiException>(() =>
            BrowserInternetCoreScope.ReadAsync(Before, () => Before,
                (_, _) => Task.FromException<bool>(new IOException("fixture-private-status")), default));
        Assert.Equal(BrowserInternetCoreScope.UnavailableMessage, refused.Message);
        Assert.Null(refused.InnerException);
    }

    [Fact]
    public async Task Cancelled_caller_cannot_accept_late_positive()
    {
        using var caller = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> admitted = BrowserInternetCoreScope.ReadAsync(Before, () => Before, (_, _) => completion.Task, caller.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admitted);
        completion.SetResult(true);
    }

    [Theory]
    [InlineData("{\"enabled\":true}", true)]
    [InlineData("{\"enabled\":false}", false)]
    [InlineData("{}", null)]
    [InlineData("{\"enabled\":\"true\"}", null)]
    [InlineData("{\"enabled\":true,\"Enabled\":false}", null)]
    [InlineData("{\"enabled\":false,\"enabled\":true}", null)]
    [InlineData("{\"enabled\":true,\"other\":0}", null)]
    [InlineData("{\"enabled\":true} {}", null)]
    public async Task Only_a_complete_canonical_boolean_can_authorize(string payload, bool? expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (expected is bool result)
            Assert.Equal(result, await BrowserInternetCoreScope.ReadResponseAsync(response, default));
        else
            await Assert.ThrowsAsync<LocalAiException>(() => BrowserInternetCoreScope.ReadResponseAsync(response, default));
    }

    [Theory]
    [InlineData("range")]
    [InlineData("encoded")]
    [InlineData("length")]
    [InlineData("oversized")]
    [InlineData("status")]
    [InlineData("media")]
    public async Task Positive_json_does_not_override_invalid_whole_response_evidence(string condition)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(condition == "oversized" ? "{\"enabled\":true}" + new string(' ', 512) : "{\"enabled\":true}",
                Encoding.UTF8, condition == "media" ? "text/plain" : "application/json")
        };
        if (condition == "range") response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-15/17");
        if (condition == "encoded") response.Content.Headers.ContentEncoding.Add("gzip");
        if (condition == "length") response.Content.Headers.ContentLength = 17;
        if (condition == "status") response.StatusCode = HttpStatusCode.PartialContent;
        await Assert.ThrowsAsync<LocalAiException>(() => BrowserInternetCoreScope.ReadResponseAsync(response, default));
    }

    [Theory]
    [InlineData("about:blank", false)]
    [InlineData("data:text/plain,fixture", false)]
    [InlineData("https://example.invalid/", true)]
    [InlineData("wss://example.invalid/", true)]
    public void Authority_witness_only_applies_to_network_resource_schemes(string address, bool expected) =>
        Assert.Equal(expected, BrowserInternetCoreScope.NeedsOnlineNetworkAuthority(address));

    [Fact]
    public async Task Reused_connections_are_never_retargeted_or_credentialed_for_a_successor()
    {
        WorkflowQueueIdentity current = Before;
        var replacement = Before with { BootstrapUtcTicks = 2, ProcessStartUtcTicks = 2, OwnerToken = "fixture-next" };
        var clients = new List<RecordingHandler>();
        using var transport = new BrowserInternetCoreTransport(() => current, peer =>
        {
            var handler = new RecordingHandler(peer);
            clients.Add(handler);
            return new HttpClient(handler);
        });
        Task<bool> Read(WorkflowQueueIdentity peer) => BrowserInternetCoreScope.ReadAsync(peer,
            () => current, transport.SendAsync, default);
        Assert.True(await Read(Before));
        Assert.True(await Read(Before));
        var old = Assert.Single(clients);
        Assert.Equal(2, old.Sends);
        current = replacement;
        Assert.True(await Read(replacement));
        Assert.True(old.Retired);
        Assert.Equal(2, clients.Count);
        var next = clients[1];
        await Assert.ThrowsAsync<LocalAiException>(() => Read(Before));
        await Assert.ThrowsAsync<LocalAiException>(() => transport.SendAsync(Before, default));
        Assert.False(next.Retired);
        Assert.Equal(1, next.Sends);
        Assert.True(await Read(replacement));
        Assert.Equal(2, next.Sends);
        Assert.Equal(2, clients.Count);
    }

    private sealed class RecordingHandler(WorkflowQueueIdentity peer) : HttpMessageHandler
    {
        internal int Sends { get; private set; }
        internal bool Retired { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.False(Retired);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new Uri(peer.Endpoint, BrowserInternetCoreScope.Route), request.RequestUri);
            Assert.Equal(peer.OwnerToken, Assert.Single(request.Headers.GetValues("X-PaRuX-Token")));
            Sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json")
            });
        }

        protected override void Dispose(bool disposing)
        {
            Retired = true;
            base.Dispose(disposing);
        }
    }

}
