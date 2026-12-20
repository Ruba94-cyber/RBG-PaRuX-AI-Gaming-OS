using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedMusicAdmissionTests
{
    private static readonly Guid Original = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly WorkflowQueueIdentity Core = new(new("http://127.0.0.1:12340/"), "fixture-only",
        11, 12, 13, "fixture.exe", "fixture-bootstrap");

    [Theory]
    [InlineData("reviewed", "absent", true, 0, 0)]
    [InlineData("reviewed", "empty", true, 0, 0)]
    [InlineData("reviewed", "valid", true, 1, 0)]
    [InlineData("reviewed", "valid", false, 0, 0)]
    [InlineData("manual", "absent", true, 0, 1)]
    [InlineData("manual", "valid", true, 0, 0)]
    [InlineData("manual", "absent", false, 0, 0)]
    public async Task Explicit_manual_selection_is_not_a_fallback_after_missing_or_failed_review(
        string choice, string pin, bool ownsVisit, int expectedReviewCalls, int expectedManualCalls)
    {
        var lane = choice == "reviewed" ? MusicComposeLane.Reviewed : MusicComposeLane.ManualLocalInventory;
        Guid? id = pin == "valid" ? Original : pin == "empty" ? Guid.Empty : null;
        int reviewCalls = 0, manualCalls = 0;
        Task<MediaAsset> Run() => ReviewedMusicTransport.DispatchComposeAsync(lane, id,
            () => ownsVisit, (receipt, _) =>
            {
                Assert.Equal(Original, receipt);
                reviewCalls++;
                return Task.FromException<MediaAsset>(new LocalAiException("Synthetic unconfirmed response."));
            }, _ =>
            {
                manualCalls++;
                return Task.FromResult(new MediaAsset { FileName = "manual-inventory.flac" });
            }, default);
        if (!ownsVisit) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else if (expectedManualCalls == 1) Assert.Equal("manual-inventory.flac", (await Run()).FileName);
        else await Assert.ThrowsAsync<LocalAiException>(Run);
        Assert.Equal(expectedReviewCalls, reviewCalls);
        Assert.Equal(expectedManualCalls, manualCalls);
    }

    [Theory]
    [InlineData("ordinary-exact", 1)]
    [InlineData("new-review", 0)]
    [InlineData("old-core-no-review", 0)]
    [InlineData("setup-not-ready", 0)]
    [InlineData("aliased-review", 0)]
    [InlineData("ambiguous-review", 0)]
    [InlineData("ranged-review", 0)]
    [InlineData("duplicate-declared-length", 0)]
    [InlineData("changed-Core-before-post", 0)]
    [InlineData("retired-view-before-post", 0)]
    [InlineData("old-Core-rejects-reviewed-route", 1)]
    [InlineData("no-longer-verified-at-admission", 1)]
    [InlineData("unconfirmed-response", 1)]
    public async Task Desktop_uses_only_the_exact_displayed_setup_receipt_and_never_resends_on_the_legacy_route(
        string scenario, int expectedPosts)
    {
        WorkflowQueueIdentity current = Core;
        bool owns = true;
        int reads = 0, posts = 0;
        var song = new MusicGenerateRequest { Prompt = "synthetic input", DurationSeconds = 12 };
        using var handler = new StubHandler(async (message, ct) =>
        {
            if (message.Method == HttpMethod.Get)
            {
                reads++;
                Assert.Equal("/api/v1/media/setup", message.RequestUri!.AbsolutePath);
                Assert.Contains("type=music", message.RequestUri.Query);
                string body = scenario switch
                {
                    "new-review" => $$"""{"ready":true,"localMusicCheckpointReviewId":"{{Guid.NewGuid():D}}"}""",
                    "old-core-no-review" => """{"ready":true}""",
                    "setup-not-ready" => $$"""{"ready":false,"localMusicCheckpointReviewId":"{{Original:D}}"}""",
                    "aliased-review" => $$"""{"ready":true,"LocalMusicCheckpointReviewId":"{{Original:D}}"}""",
                    "ambiguous-review" => $$"""{"ready":true,"localMusicCheckpointReviewId":"{{Original:D}}","LocalMusicCheckpointReviewId":"{{Original:D}}"}""",
                    _ => $$"""{"ready":true,"localMusicCheckpointReviewId":"{{Original:D}}"}"""
                };
                if (scenario == "changed-Core-before-post") current = current with { ProcessStartUtcTicks = 22 };
                if (scenario == "retired-view-before-post") owns = false;
                var response = Reply(HttpStatusCode.OK, body);
                if (scenario == "ranged-review") response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-5/6");
                if (scenario == "duplicate-declared-length")
                    response.Content.Headers.TryAddWithoutValidation("Content-Length", [body.Length.ToString(), "1"]);
                return response;
            }
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("/api/v2/music/generate-reviewed", message.RequestUri!.AbsolutePath);
            posts++;
            var request = await message.Content!.ReadFromJsonAsync<ReviewedMusicGenerateRequest>(cancellationToken: ct);
            Assert.NotNull(request);
            Assert.Equal(Original, request.CheckpointReviewId);
            Assert.Equal(song.Prompt, request.Request.Prompt);
            return scenario switch
            {
                "old-Core-rejects-reviewed-route" => Reply(HttpStatusCode.NotFound, "{}"),
                "no-longer-verified-at-admission" => Reply(HttpStatusCode.PreconditionFailed, "{}"),
                "unconfirmed-response" => Reply(HttpStatusCode.BadGateway, "{}"),
                _ => Reply(HttpStatusCode.OK, """{"mediaType":"audio/flac","fileName":"fixture.flac"}""")
            };
        });
        using var http = new HttpClient(handler);
        async Task<MediaAsset> Run() => await ReviewedMusicTransport.SendReviewedAsync(Core,
            () => current, () => owns, http, song, Original, default);
        if (scenario is "changed-Core-before-post" or "retired-view-before-post")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else if (scenario == "ordinary-exact") Assert.Equal("fixture.flac", (await Run()).FileName);
        else await Assert.ThrowsAsync<LocalAiException>(Run);
        Assert.Equal(1, reads);
        Assert.Equal(expectedPosts, posts);
    }

    [Fact]
    public void The_core_holds_the_same_verified_observation_and_refuses_a_same_shape_replacement_or_retirement()
    {
        Proof? current = new("synthetic-stamp");
        var originallyReviewed = current;
        var handle = new Held();
        int opened = 0;
        using var gate = ReviewedMusicCheckpointAdmission.Open(() => current, proof =>
        {
            Assert.Same(originallyReviewed, proof);
            opened++;
            return handle;
        }, default);
        gate.RequireCurrent(default);
        Assert.Equal(1, opened);
        Assert.False(handle.Disposed);
        current = new("synthetic-stamp");
        Assert.Throws<InvalidDataException>(() => gate.RequireCurrent(default));
        current = originallyReviewed;
        handle.Valid = false;
        Assert.Throws<InvalidDataException>(() => gate.RequireCurrent(default));
        Assert.False(handle.Disposed);
        gate.Dispose();
        Assert.True(handle.Disposed);
    }

    [Fact]
    public void A_receipt_that_changes_during_the_held_file_observation_never_reaches_generation()
    {
        Proof? current = new("synthetic-stamp");
        var handle = new Held { OnObserve = () => current = new("synthetic-stamp") };
        Assert.Throws<InvalidDataException>(() => ReviewedMusicCheckpointAdmission.Open(() => current, _ => handle, default));
        Assert.True(handle.Disposed);
        current = null;
        Assert.Throws<InvalidDataException>(() => ReviewedMusicCheckpointAdmission.Open(() => current,
            _ => throw new InvalidOperationException("Do not open without a receipt."), default));
    }

    [Theory]
    [InlineData("desktop", true, true)]
    [InlineData("desktop", false, false)]
    [InlineData("browser", true, false)]
    [InlineData("paired", true, false)]
    [InlineData("api", true, false)]
    [InlineData(null, true, false)]
    public void Existing_owner_gate_cannot_be_substituted_by_a_browser_or_paired_principal(
        string? role, bool loopback, bool admitted)
    {
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
        if (role is not null) request.Items["PaRuXOwner"] = role;
        Assert.Equal(admitted, DesktopOwnerRouteExtensions.IsDesktopOwner(request));
    }

    [Fact]
    public void The_guided_route_preserves_owner_authority_and_legacy_music_is_separately_wired()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root.FullName, path));
        var programme = Read("src/PaRuX.Server/Program.cs");
        int old = programme.IndexOf("app.MapPost(\"/api/v1/music/generate\"", StringComparison.Ordinal);
        int reviewed = programme.IndexOf("app.MapPost(\"/api/v2/music/generate-reviewed\"", StringComparison.Ordinal);
        int end = programme.IndexOf("app.MapGamingEndpoints();", reviewed, StringComparison.Ordinal);
        Assert.True(old >= 0 && old < reviewed && reviewed < end);
        Assert.Contains("music.GenerateAsync(request, linked.Token)", programme[old..reviewed]);
        Assert.Contains("music.GenerateReviewedAsync(request, setup, linked.Token)", programme[reviewed..end]);
        Assert.Contains("}).RequireDesktopOwner();", programme[reviewed..end]);
        Assert.DoesNotContain("AllowAnonymous", programme[reviewed..end]);
        var portal = Read("src/PaRuX.App/Views/CreateWorkspaceView.Music.cs");
        Assert.Contains("run.Click += async (_, _) => await GenerateMusicAsync(MusicComposeLane.Reviewed);", portal);
        Assert.Contains("manual.Click += async (_, _) => await GenerateMusicAsync(MusicComposeLane.ManualLocalInventory);", portal);
        Assert.Contains("Guid? expectedReview = reviewed ? _musicSetup?.CaptureCurrentMusicReview() : null", portal);
        Assert.Contains("DispatchComposeAsync(lane, expectedReview,", portal);
        Assert.Contains("GenerateReviewedAsync(request, review, OwnsReview, ct)", portal);
        Assert.Contains("ct => MusicClient.Current.GenerateAsync(request, ct)", portal);
        Assert.Contains("Compose without verification", portal);
        var ordinaryClient = Read("src/PaRuX.App/Services/MusicClient.cs");
        Assert.Contains("/api/v1/music/generate", ordinaryClient);
        var service = Read("src/PaRuX.Server/MusicService.cs");
        int hold = service.IndexOf("using var admission = reviewed?.Invoke(ct);", StringComparison.Ordinal);
        int gpuQueue = service.IndexOf(".AcquireAsync(MediaIdleReleaseService.MusicJobOwner", StringComparison.Ordinal);
        int runtime = service.IndexOf("await _runtime.PrepareForExclusiveMediaAsync(ct)", StringComparison.Ordinal);
        int queue = service.IndexOf("string promptId = await QueueAsync(workflow, ct)", StringComparison.Ordinal);
        Assert.True(hold >= 0 && hold < gpuQueue && gpuQueue < runtime && runtime < queue);
        Assert.Contains("admission?.RequireCurrent(ct);", service[gpuQueue..runtime]);
        Assert.Contains("admission?.RequireCurrent(ct);\n            ", service[(queue - 64)..queue]);
    }

    private sealed record Proof(string Stamp);
    private sealed class Held : LocalDepthPackStorage.IReviewedAssetLease
    {
        public bool Valid = true;
        public bool Disposed;
        public Action? OnObserve;
        public bool StillMatches() { OnObserve?.Invoke(); return Valid && !Disposed; }
        public void Dispose() => Disposed = true;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
