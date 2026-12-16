using System.Net;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateColdChildTransportTests
{
    private static readonly string Runtime = Path.GetFullPath(Path.Combine("synthetic", "llama-server.exe"));
    private static readonly ExpectedPeerIdentity Child = new(7, 120, Runtime);

    [Theory]
    [InlineData("identity-unavailable")]
    [InlineData("pid-replacement")]
    [InlineData("generation-replacement")]
    [InlineData("image-replacement")]
    [InlineData("relative-image")]
    public void Exact_owned_child_requires_matching_independent_process_generation_and_image(string scenario)
    {
        ExpectedPeerIdentity? observed = scenario switch
        {
            "identity-unavailable" => null,
            "pid-replacement" => Child with { ProcessId = 8 },
            "generation-replacement" => Child with { StartTimeUtcTicks = 122 },
            "image-replacement" => Child with { ImagePath = Path.GetFullPath("another.exe") },
            _ => Child with { ImagePath = "llama-server.exe" }
        };
        Assert.Null(CandidateColdChildTransport.Pin(7, 120, Runtime, observed));
        Assert.Equal(Child, CandidateColdChildTransport.Pin(7, 120, Runtime, Child));
    }

    [Fact]
    public void Only_pinned_IPv4_listener_can_supply_a_connected_peer()
    {
        const int port = 31234;
        Assert.Equal(Child, Assert.Single(CandidateColdChildTransport.SelectPeer(new(IPAddress.Loopback, port), port, Child)));
        Assert.Empty(CandidateColdChildTransport.SelectPeer(new(IPAddress.Loopback, port + 1), port, Child));
        Assert.Empty(CandidateColdChildTransport.SelectPeer(new(IPAddress.IPv6Loopback, port), port, Child));
        Assert.Empty(CandidateColdChildTransport.SelectPeer(new(IPAddress.Parse("192.0.2.1"), port), port, Child));
    }

    [Theory]
    [InlineData("http://127.0.0.1:31335/health")]
    [InlineData("http://localhost:31334/v1/models")]
    [InlineData("https://127.0.0.1:31334/v1/chat/completions")]
    [InlineData("http://user@127.0.0.1:31334/v1/chat/completions")]
    public async Task Guard_refuses_other_endpoints_before_any_headers_or_content_reach_the_transport(string endpoint)
    {
        var fake = new InertTransport();
        using var client = new HttpClient(CandidateColdChildTransport.Guard(31334, () => true, fake));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = new StringContent("not forwarded") };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer synthetic");
        var denied = await Record.ExceptionAsync(() => client.SendAsync(request));
        Assert.NotNull(denied);
        Assert.True(CandidateColdChildTransport.IsRefusal(denied));
        Assert.Empty(fake.Routes);
    }

    [Fact]
    public async Task Readiness_and_request_reuse_are_all_fenced_by_the_same_live_child()
    {
        var current = true;
        var fake = new InertTransport();
        using var client = new HttpClient(CandidateColdChildTransport.Guard(31334, () => current, fake))
            { BaseAddress = new("http://127.0.0.1:31334") };
        using var health = await client.GetAsync("/health");
        using var models = await client.GetAsync("/v1/models");
        using var message = new StringContent("synthetic prompt");
        using var completion = await client.PostAsync("/v1/chat/completions", message);
        current = false;
        var denied = await Record.ExceptionAsync(() => client.GetAsync("/health"));
        Assert.NotNull(denied);
        Assert.True(CandidateColdChildTransport.IsRefusal(denied));
        Assert.Equal(new[] { "/health", "/v1/models", "/v1/chat/completions" }, fake.Routes);
    }

    [Fact]
    public async Task Response_from_a_generation_that_ended_during_headers_is_discarded()
    {
        var current = true;
        var fake = new InertTransport(() => current = false);
        using var client = new HttpClient(CandidateColdChildTransport.Guard(31334, () => current, fake))
            { BaseAddress = new("http://127.0.0.1:31334") };
        var denied = await Record.ExceptionAsync(() => client.GetAsync("/health", HttpCompletionOption.ResponseHeadersRead));
        Assert.NotNull(denied);
        Assert.True(CandidateColdChildTransport.IsRefusal(denied));
        Assert.True(fake.Content.Disposed);
        Assert.Single(fake.Routes);
    }

    private sealed class InertTransport(Action? retire = null) : HttpMessageHandler
    {
        internal List<string> Routes { get; } = new();
        internal TrackableContent Content { get; private set; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Routes.Add(request.RequestUri!.AbsolutePath);
            retire?.Invoke();
            Content = new TrackableContent();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Content });
        }
    }

    private sealed class TrackableContent() : ByteArrayContent([])
    {
        internal bool Disposed { get; private set; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
