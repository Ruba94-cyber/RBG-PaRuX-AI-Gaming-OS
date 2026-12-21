using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OwnedComfyVideoPreflightTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:8188/");
    private static OwnedComfyVideoLaunch Launch() => new(new(42, 17, "fixture-python"),
        new("fixture-runtime", true, new("v0.4.0", "fixture")), Endpoint);
    private const string Nodes = """{"ClipLoader":{"input":{"required":{"model":[["verified.gguf"],{}]}}}}""";
    private const string Stats = """{"system":{"comfyui_version":"0.4.0"}}""";
    private static JsonObject Graph(string model = "verified.gguf") => new()
    {
        ["prompt"] = new JsonObject { ["1"] = new JsonObject
        {
            ["class_type"] = "ClipLoader", ["inputs"] = new JsonObject { ["model"] = model }
        } }
    };

    [Theory]
    [InlineData(true, "desktop", "video", "Standard", false, false, 1, true)]
    [InlineData(false, "desktop", "video", "Standard", false, false, 1, false)]
    [InlineData(true, "paired", "video", "Standard", false, false, 1, false)]
    [InlineData(true, "desktop", "image", "Standard", false, false, 1, false)]
    [InlineData(true, "desktop", "video", "Uncensored", false, false, 1, false)]
    [InlineData(true, "desktop", "video", "Standard", true, false, 1, false)]
    [InlineData(true, "desktop", "video", "Standard", false, true, 1, false)]
    [InlineData(true, "desktop", "video", "Standard", false, false, 2, false)]
    public void ScopeIsExact(bool desktop, string owner, string type, string lane,
        bool conditioned, bool storyboard, int clips, bool expected) =>
        Assert.Equal(expected, StandardVideoPreflightLease.Eligible(desktop, owner, type, lane, conditioned, storyboard, clips));

    [Fact]
    public async Task CurrentWriterAndReferenceMustRemainTheSame()
    {
        var coordinator = new MediaExecutionCoordinator();
        using var writer = await coordinator.AcquireAsync("media:video", default);
        var lease = new StandardVideoPreflightLease(coordinator, writer);
        var first = Launch();
        OwnedComfyVideoLaunch? launch = first;
        Uri endpoint = Endpoint;
        bool peerMatches = true;
        OwnedComfyVideoPreflight? Pick() => OwnedComfyVideoPreflight.TrySelect(Endpoint,
            () => endpoint, () => launch, lease.IsCurrent, _ => peerMatches);
        Assert.True(lease.IsCurrent());
        var chosen = Assert.IsType<OwnedComfyVideoPreflight>(Pick());
        Assert.Same(first, chosen.Launch);
        peerMatches = false;
        Assert.False(chosen.IsCurrent());
        Assert.Null(Pick());
        peerMatches = true;
        endpoint = new Uri("http://127.0.0.1:8189/");
        Assert.False(chosen.IsCurrent());
        Assert.Null(Pick());
        endpoint = Endpoint;
        launch = first with { };
        Assert.False(chosen.IsCurrent());
        launch = first;
        writer.Dispose();
        using var successor = await coordinator.AcquireAsync("media:video", default);
        Assert.False(chosen.IsCurrent());
        Assert.Null(Pick());
    }

    [Theory]
    [InlineData(0, 0, "42", true)]
    [InlineData(0, 0, "43", false)]
    [InlineData(0, 1, "42", false)]
    [InlineData(18000, 0, "42", false)]
    [InlineData(0, 0, "42                                                                ", false)]
    public void RepeatedIdentityAndPidReadsStayBounded(int padding, int changedStart, string pid, bool expected)
    {
        var peer = Launch().Peer;
        string identity = System.Text.Json.JsonSerializer.Serialize(
            new LocalAiProcessManager.ManagedProcessRecord(peer.ProcessId, peer.StartTimeUtcTicks + changedStart, peer.ImagePath));
        using var identityBytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(identity + new string(' ', padding)));
        using var pidBytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(pid));
        Assert.Equal(expected, OwnedComfyVideoPreflight.MatchesBoundedLaunchFiles(identityBytes, pidBytes, peer));
        Assert.InRange(identityBytes.Position, 0, (16 * 1024) + 1);
        Assert.InRange(pidBytes.Position, 0, 65);
    }

    [Theory]
    [InlineData("none", 2, true)]
    [InlineData("retire0", 0, false)]
    [InlineData("retire1", 1, false)]
    [InlineData("retire2", 2, false)]
    [InlineData("badjson", 2, false)]
    [InlineData("notstats", 2, false)]
    [InlineData("status", 2, false)]
    [InlineData("unoffered", 2, false)]
    public async Task SelectedCatalogueReadsExactPairOrFailsWithoutFallback(string scenario, int sent, bool success)
    {
        bool live = scenario != "retire0";
        var exact = new OwnedComfyVideoPreflight(Launch(), () => live);
        var recorder = new Recorder((path, count) =>
        {
            if (scenario == "retire" + count) live = false;
            if (path == "/object_info") return Reply(Nodes);
            return scenario switch
            {
                "badjson" => Reply("{"),
                "notstats" => Reply("{}"),
                "status" => Reply(Stats, HttpStatusCode.ServiceUnavailable),
                _ => Reply(Stats)
            };
        });
        Task Run() => ComfyLivePreflight.EnsureOwnedVideoSubmittableAsync(exact,
            Graph(scenario == "unoffered" ? "other.gguf" : "verified.gguf"), default, "0.4.0",
            () => new HttpClient(new OwnedComfyVideoPreflight.CatalogHandler(Endpoint, exact.IsCurrent, recorder)));
        if (success) await Run();
        else
        {
            var refusal = await Assert.ThrowsAsync<MediaDependencyException>(Run);
            if (scenario != "unoffered") Assert.Equal("comfyui_unreachable", refusal.Error.Reason);
            else Assert.NotEqual("comfyui_unreachable", refusal.Error.Reason);
        }
        Assert.Equal(new[] { "GET /object_info", "GET /system_stats" }.Take(sent), recorder.Seen);
    }

    [Theory]
    [InlineData("POST", "object_info", false)]
    [InlineData("GET", "history", false)]
    [InlineData("GET", "object_info", true)]
    [InlineData("GET", "http://127.0.0.1:8189/object_info", false)]
    [InlineData("GET", "object_info?different=1", false)]
    public async Task NarrowHandlerDoesNotPermitOtherTransport(string method, string target, bool hasBody)
    {
        var recorder = new Recorder((_, _) => Reply(Nodes));
        using var http = new HttpClient(new OwnedComfyVideoPreflight.CatalogHandler(Endpoint, () => true, recorder));
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(Endpoint, target));
        if (hasBody) request.Content = new StringContent("{}");
        await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(request));
        Assert.Empty(recorder.Seen);
    }

    [Fact]
    public async Task GenericCatalogueStillTreatsStatsAsAdvisory()
    {
        var recorder = new Recorder((path, _) => path == "/object_info" ? Reply(Nodes)
            : Reply("{}", HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(recorder);
        await ComfyLivePreflight.EnsureSubmittableAsync(http, Endpoint, Graph(), default);
        Assert.Equal(new[] { "GET /object_info", "GET /system_stats" }, recorder.Seen);
    }

    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json) };

    private sealed class Recorder(Func<string, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Seen { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string path = request.RequestUri!.AbsolutePath;
            Seen.Add(request.Method.Method + " " + path);
            return Task.FromResult(respond(path, Seen.Count));
        }
    }
}
