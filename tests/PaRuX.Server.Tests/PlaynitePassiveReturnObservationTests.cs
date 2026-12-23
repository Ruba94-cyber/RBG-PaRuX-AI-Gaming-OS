using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlaynitePassiveReturnObservationTests
{
    private static ServerBootstrap Running() =>
        new() { Endpoint = "http://127.0.0.1:12345/", Token = "fixture" };

    [Fact]
    public async Task Missing_existing_core_does_not_send_or_retry_the_status_request()
    {
        int probes = 0;
        using var transport = new InertHttp((_, _) => throw new InvalidOperationException("Unexpected status request."));
        using var client = new HttpClient(transport);
        Assert.Null(await PlayniteReturnObservation.ReadAsync(_ =>
        {
            probes++;
            return Task.FromResult<ServerBootstrap?>(null);
        }, client, default));
        Assert.Equal(1, probes);
        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task Existing_core_is_queried_once_with_live_status_and_its_own_token()
    {
        var epoch = Guid.NewGuid();
        using var transport = new InertHttp((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("http://127.0.0.1:12345/api/v1/gaming/playnite/status?live=true", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("X-PaRuX-Token")));
            return Reply(HttpStatusCode.OK, $$$"""{"component":{},"session":{"launcherEpoch":"{{{epoch}}}","processObservationSequence":9}}""");
        });
        using var client = new HttpClient(transport);
        var status = Assert.IsType<PlayniteStatusDto>(await PlayniteReturnObservation.ReadAsync(
            _ => Task.FromResult<ServerBootstrap?>(Running()), client, default));
        Assert.Equal(epoch, status.Session.LauncherEpoch);
        Assert.Equal(9, status.Session.ProcessObservationSequence);
        Assert.Equal(1, transport.Requests);
    }

    [Theory]
    [InlineData("forbidden")]
    [InlineData("partial")]
    [InlineData("ranged-200")]
    [InlineData("bad-json")]
    [InlineData("null-session")]
    [InlineData("null-settings")]
    [InlineData("unreachable")]
    public async Task An_unconfirmed_read_does_not_throw_or_supply_a_close_status(string scenario)
    {
        using var transport = new InertHttp((_, _) =>
        {
            if (scenario == "unreachable") throw new HttpRequestException();
            var response = Reply(scenario switch { "forbidden" => HttpStatusCode.Forbidden,
                "partial" => HttpStatusCode.PartialContent, _ => HttpStatusCode.OK }, scenario switch
                {
                    "bad-json" => "{",
                    "null-session" => """{"component":{},"session":null}""",
                    "null-settings" => """{"component":{},"session":{},"settings":null}""",
                    _ => """{"component":{},"session":{"paRuXLaunchedClosedCounter":12}}"""
                });
            if (scenario == "ranged-200") response.Content.Headers.TryAddWithoutValidation("Content-Range", "malformed");
            return response;
        });
        using var client = new HttpClient(transport);
        Assert.Null(await PlayniteReturnObservation.ReadAsync(
            _ => Task.FromResult<ServerBootstrap?>(Running()), client, default));
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task Cancellation_while_authenticating_an_existing_core_refuses_the_late_result()
    {
        using var stop = new CancellationTokenSource();
        using var transport = new InertHttp((_, _) => throw new InvalidOperationException("Unexpected status request."));
        using var client = new HttpClient(transport);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlayniteReturnObservation.ReadAsync(_ =>
        {
            stop.Cancel();
            return Task.FromResult<ServerBootstrap?>(Running());
        }, client, stop.Token));
        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public void Desktop_return_loop_uses_only_the_passive_probe_while_reviewed_switch_keeps_its_live_read()
    {
        string start = Source("MainWindow.PlayniteStartup.cs");
        string client = Source("Services", "PlayniteClient.cs");
        int worker = start.IndexOf("await PlayniteReturnWatcher.RunAsync(", StringComparison.Ordinal);
        int epoch = start.IndexOf("expectedLauncherEpoch: expectedLauncherEpoch", worker, StringComparison.Ordinal);
        string watch = start[worker..epoch];
        Assert.Contains("PlayniteClient.Current.ObserveRunningReturnStatusAsync", watch);
        Assert.DoesNotContain("GetLiveStatusAsync", watch);
        // 09e8d05c9: the reviewed switch still reads live status, now only from the admitted Core.
        Assert.Contains("var before = await PlayniteClient.Current.ReadControllerSwitchStatusAsync(peer, CanDispatch);", start[..worker]);
        Assert.Matches(@"ReadControllerSwitchStatusAsync\([^;]*=>\s*SendReviewedStartupRequestAsync<PlayniteStatusDto>\(peer, HttpMethod\.Get, Root \+ ""/status\?live=true""", client);
        int passive = client.IndexOf("internal Task<PlayniteStatusDto?> ObserveRunningReturnStatusAsync", StringComparison.Ordinal);
        Assert.True(passive >= 0);
        string adapter = client[passive..client.IndexOf("ObserveControllerSessionAsync", passive, StringComparison.Ordinal)];
        Assert.Contains("PlayniteReturnObservation.ReadAsync", adapter);
        Assert.Contains("TryGetAuthenticatedRunningAsync", adapter);
        Assert.DoesNotContain("EnsureRunningAsync", adapter);
    }

    private static string Source(params string[] parts)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine([root.FullName, "src", "PaRuX.App", .. parts]));
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class InertHttp(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ++Requests;
            return Task.FromResult(respond(request, ct));
        }
    }
}
