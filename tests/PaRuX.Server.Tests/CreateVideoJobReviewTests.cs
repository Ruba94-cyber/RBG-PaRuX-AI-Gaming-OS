using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoJobReviewTests
{
    private const string Id = "123456789012345678901234567890ab";
    private static readonly DateTime Boot = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly WorkflowQueueIdentity Core = new(new Uri("http://127.0.0.1:9200/"), "token", 19, 27,
        Boot.Ticks, "Core", "Bootstrap");

    private static ServerBootstrap Bootstrap() =>
        new() { Endpoint = Core.Endpoint.ToString(), Token = Core.OwnerToken, ProcessId = Core.ProcessId, StartedUtc = Boot };

    private static MediaJobStatus Accepted() => new() { Id = Id, Type = "video", Status = "queued" };

    [Fact]
    public void Capture_requires_exact_bootstrap_and_does_not_inherit_missing_other_or_replaced_peer_receipts()
    {
        Assert.NotNull(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        var other = Core with { ProcessStartUtcTicks = 28 };
        Assert.Null(CreateVideoJobReview.Capture(Bootstrap(), Core, other, Accepted()));
        Assert.Null(CreateVideoJobReview.Capture(Bootstrap(), null, Core, Accepted()));
        var bootstrap = Bootstrap();
        bootstrap.StartedUtc = Boot.AddTicks(1);
        Assert.Null(CreateVideoJobReview.Capture(bootstrap, Core, Core, Accepted()));
        var job = Accepted();
        job.Type = "image";
        Assert.Null(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, job));
        job = Accepted();
        job.Id = "not-a-job";
        Assert.Null(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, job));
    }

    [Theory]
    [InlineData("queued", "queued")]
    [InlineData("running", "running")]
    [InlineData("cancelling", "cancelling")]
    [InlineData("completed", "completed")]
    [InlineData("failed", "failed")]
    [InlineData("cancelled", "cancelled")]
    [InlineData("unknown", null)]
    public async Task Checks_only_original_job_and_reports_only_an_admitted_coarse_state(string status, string? expected)
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        int reads = 0;
        var result = await review.ReadAsync(() => true, () => Core, (identity, id, _) =>
        {
            reads++;
            Assert.Same(Core, identity);
            Assert.Equal(Id, id);
            return Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(Id, "video", status));
        }, default);
        Assert.Equal(expected, result);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Retired_visit_or_replaced_core_prevents_dispatch_and_discards_late_observation()
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        var other = Core with { ProcessStartUtcTicks = 28 };
        Assert.Null(await review.ReadAsync(() => true, () => other, (_, _, _) => throw new InvalidOperationException(), default));
        Assert.Null(await review.ReadAsync(() => false, () => Core, (_, _, _) => throw new InvalidOperationException(), default));
        WorkflowQueueIdentity current = Core;
        Assert.Null(await review.ReadAsync(() => true, () => current, (_, _, _) =>
        {
            current = other;
            return Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(Id, "video", "completed"));
        }, default));
        bool owns = true;
        Assert.Null(await review.ReadAsync(() => owns, () => Core, (_, _, _) =>
        {
            owns = false;
            return Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(Id, "video", "cancelled"));
        }, default));
        Assert.Null(await review.ReadAsync(() => true, () => Core, (_, _, _) => throw new InvalidOperationException(), new CancellationToken(true)));
    }

    [Theory]
    [InlineData("123456789012345678901234567890cd", "video")]
    [InlineData(Id, "image")]
    public async Task Refuses_wrong_job_or_type_even_after_valid_capture(string id, string type)
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        Assert.Null(await review.ReadAsync(() => true, () => Core,
            (_, _, _) => Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(id, type, "completed")), default));
    }

    [Fact]
    public async Task Unanswered_create_video_cancel_does_not_hold_the_operation_open()
    {
        using var release = new CancellationTokenSource();
        using var handler = new CancellationHandler(release.Token);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            await MediaJobCancellation.RequestCancellationAsync(client, "http://127.0.0.1:9200", "test-token", Id,
                boundedCreateVideo: true).WaitAsync(TimeSpan.FromSeconds(8));

            Assert.Equal(1, handler.Requests);
            Assert.Equal(HttpMethod.Post, handler.Method);
            Assert.Equal("/api/v1/jobs/" + Id + "/cancel", handler.Path);
            Assert.Equal("test-token", handler.Token);
            Assert.True(handler.TransportCancelled);
        }
        finally { release.Cancel(); }
    }

    [Fact]
    public void Ordinary_Create_image_only_bounds_stop_after_an_exact_accepted_receipt()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MediaJobClient.cs"));
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/CreateWorkspaceView.cs"));
        Assert.Contains("createImageStop: request.Type is \"image\" or \"img2img\" or \"edit\" or \"inpaint\"", client);
        int check = client.IndexOf("if (!MediaJobReceiptPolicy.Matches(created, created.Id, expectedType))", StringComparison.Ordinal);
        int admitted = client.IndexOf("jobId = created.Id;", StringComparison.Ordinal);
        Assert.True(check >= 0 && admitted > check);
        Assert.Contains("if (createImageStop && MediaJobReceiptPolicy.IsJobId(jobId))", client);
        Assert.Contains("if (observedCancelled) throw;", client);
        Assert.Contains("boundedCreateVideo: true).ConfigureAwait(false);", client);
        Assert.Contains("throw new CreateImageStopUnconfirmedException(ct);", client);
        Assert.Contains("catch (MediaJobClient.CreateImageStopUnconfirmedException)", view);
        Assert.Contains("Stopped waiting for the image. Cancellation is not yet confirmed.", view);
    }

    [Fact]
    public async Task Ordinary_media_cancel_keeps_waiting_for_its_existing_response()
    {
        using var release = new CancellationTokenSource();
        using var handler = new CancellationHandler(release.Token);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        Task request = MediaJobCancellation.RequestCancellationAsync(client, "http://127.0.0.1:9200", "test-token", Id,
            boundedCreateVideo: false);
        try
        {
            Assert.Equal(1, handler.Requests);
            Assert.False(request.IsCompleted);
            Assert.False(handler.TransportCancelled);
        }
        finally { release.Cancel(); }
        await request.WaitAsync(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task Create_video_cancel_does_not_read_an_unused_response_body()
    {
        using var content = new UnreadableContent();
        using var handler = new CancelResponseHandler(content);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        await MediaJobCancellation.RequestCancellationAsync(client, "http://127.0.0.1:9200", "test-token", Id,
            boundedCreateVideo: true).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(0, content.ReadAttempts);
    }

    [Theory]
    [InlineData("queued", true)]
    [InlineData("running", true)]
    [InlineData("cancelling", false)]
    [InlineData("completed", false)]
    [InlineData("failed", false)]
    [InlineData("cancelled", false)]
    [InlineData("unknown", false)]
    public async Task Explicit_stop_dispatches_only_for_the_exact_fresh_active_receipt(string status, bool sends)
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        int reads = 0, stops = 0;
        var result = await review.StopAsync(() => true, () => Core, (core, id, _) =>
        {
            Assert.Same(Core, core);
            Assert.Equal(Id, id);
            reads++;
            return Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(id, "video", status));
        }, (core, id, _) =>
        {
            Assert.Equal(1, reads);
            Assert.Same(Core, core);
            Assert.Equal(Id, id);
            stops++;
            return Task.FromResult(true);
        }, default);
        Assert.Equal(sends ? CreateVideoJobReview.StopResult.Requested : CreateVideoJobReview.StopResult.NotSent, result);
        Assert.Equal(sends ? 1 : 0, stops);
        Assert.Equal(sends, review.StopAttempted);
        if (sends)
            Assert.Equal(CreateVideoJobReview.StopResult.NotSent, await review.StopAsync(() => true, () => Core,
                (_, _, _) => throw new InvalidOperationException("Do not retry"), (_, _, _) => throw new InvalidOperationException(), default));
    }

    [Theory]
    [InlineData("changed Core")]
    [InlineData("retired visit")]
    [InlineData("cancelled visit")]
    [InlineData("wrong id")]
    [InlineData("wrong type")]
    public async Task Stale_or_unrelated_active_status_never_reaches_the_cancellation_transport(string scenario)
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        WorkflowQueueIdentity current = Core;
        bool owns = true;
        using var cts = new CancellationTokenSource();
        var result = await review.StopAsync(() => owns, () => current, async (_, _, _) =>
        {
            await Task.Yield();
            if (scenario == "changed Core") current = Core with { ProcessStartUtcTicks = 99 };
            if (scenario == "retired visit") owns = false;
            if (scenario == "cancelled visit") cts.Cancel();
            return new(scenario == "wrong id" ? "123456789012345678901234567890cd" : Id,
                scenario == "wrong type" ? "image" : "video", "running");
        }, (_, _, _) => throw new InvalidOperationException("Stale receipt can never stop a job"), cts.Token);
        Assert.Equal(CreateVideoJobReview.StopResult.NotSent, result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Double_click_or_unconfirmed_reply_never_sends_another_cancellation(bool replacedAfterDispatch)
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        WorkflowQueueIdentity current = Core;
        TaskCompletionSource<bool> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0;
        Task<CreateVideoJobReview.StopResult> first = review.StopAsync(() => true, () => current,
            (_, _, _) => Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(Id, "video", "running")),
            (core, id, _) => { Assert.Same(Core, core); Assert.Equal(Id, id); stops++; return response.Task; }, default);
        Assert.Equal(CreateVideoJobReview.StopResult.NotSent, await review.StopAsync(() => true, () => current,
            (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(), default));
        if (replacedAfterDispatch) current = Core with { ProcessStartUtcTicks = 99 };
        response.SetResult(replacedAfterDispatch);
        Assert.Equal(CreateVideoJobReview.StopResult.Unconfirmed, await first);
        Assert.Equal(1, stops);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_only_failure_does_not_spend_a_later_explicit_stop(bool throws)
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        var unavailable = review.StopAsync(() => true, () => Core, (_, _, _) =>
            throws ? Task.FromException<CreateVideoJobReview.StatusResponse?>(new HttpRequestException())
                : Task.FromResult<CreateVideoJobReview.StatusResponse?>(null),
            (_, _, _) => throw new InvalidOperationException("No POST during missing status"), default);
        if (throws) await Assert.ThrowsAsync<HttpRequestException>(() => unavailable);
        else Assert.Equal(CreateVideoJobReview.StopResult.NotSent, await unavailable);
        Assert.False(review.StopAttempted);

        int stops = 0;
        var result = await review.StopAsync(() => true, () => Core,
            (_, _, _) => Task.FromResult<CreateVideoJobReview.StatusResponse?>(new(Id, "video", "running")),
            (_, _, _) => { stops++; return Task.FromResult(true); }, default);
        Assert.Equal(CreateVideoJobReview.StopResult.Requested, result);
        Assert.True(review.StopAttempted);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task Waiting_for_status_serializes_stop_and_a_throwing_post_spends_it()
    {
        var review = Assert.IsType<CreateVideoJobReview>(CreateVideoJobReview.Capture(Bootstrap(), Core, Core, Accepted()));
        var status = new TaskCompletionSource<CreateVideoJobReview.StatusResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CreateVideoJobReview.StopResult> first = review.StopAsync(() => true, () => Core,
            (_, _, _) => status.Task, (_, _, _) => throw new HttpRequestException(), default);
        Assert.False(review.StopAttempted);
        Assert.Equal(CreateVideoJobReview.StopResult.NotSent, await review.StopAsync(() => true, () => Core,
            (_, _, _) => throw new InvalidOperationException("No competing preflight"), (_, _, _) => throw new InvalidOperationException(), default));
        status.SetResult(new(Id, "video", "queued"));
        await Assert.ThrowsAsync<HttpRequestException>(() => first);
        Assert.True(review.StopAttempted);
        Assert.Equal(CreateVideoJobReview.StopResult.NotSent, await review.StopAsync(() => true, () => Core,
            (_, _, _) => throw new InvalidOperationException("No retry after POST"), (_, _, _) => throw new InvalidOperationException(), default));
    }

    private sealed class CancelResponseHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted) { Content = content });
    }

    private sealed class UnreadableContent : HttpContent
    {
        internal int ReadAttempts;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            ReadAttempts++;
            return Task.FromException(new IOException("The cancel response body is not needed."));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CancellationHandler(CancellationToken release) : HttpMessageHandler
    {
        internal int Requests;
        internal HttpMethod? Method;
        internal string? Path;
        internal string? Token;
        internal bool TransportCancelled;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Method = request.Method;
            Path = request.RequestUri?.AbsolutePath;
            Token = System.Linq.Enumerable.Single(request.Headers.GetValues("X-PaRuX-Token"));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, release);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                TransportCancelled = ct.IsCancellationRequested;
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public void Review_uses_only_metadata_on_same_attested_core_and_is_not_resume_or_save()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/CreateWorkspaceView.VideoRecovery.cs"));
        Assert.Contains("OwnsInterruptedVideoVisit(visit)", view);
        Assert.Contains("TryReadReviewedCoreIdentity", view);
        Assert.Contains("MediaJobClient.ReadReviewedVideoJobAsync", view);
        Assert.DoesNotContain("SaveMediaAssetAsync(", view);
        Assert.DoesNotContain("GenerateMediaAsync(", view);
        Assert.DoesNotContain("AttachAsync(", view);

        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MediaJobClient.cs"));
        int a = client.IndexOf("ReadReviewedVideoJobAsync", StringComparison.Ordinal);
        int b = client.IndexOf("StopReviewedVideoJobAsync", a, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        var read = client[a..b];
        Assert.Contains("SendReviewedAsync", read);
        Assert.Contains("/api/v2/mobile/media-jobs/", read);
        Assert.Contains("method: HttpMethod.Get", read);
        Assert.DoesNotContain("/api/v1/jobs/", read);
        Assert.DoesNotContain("EnsureRunning", read);
        Assert.Contains("boundedCreateVideo: expectedType == \"video\" && acceptedVideo is not null", client);
    }
    [Fact]
    public void Stop_card_uses_exact_reviewed_owner_transport_and_reports_requests_not_terminal_status()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/CreateWorkspaceView.VideoRecovery.cs"));
        Assert.Contains("!review.StopAttempted && CreateVideoJobReview.IsStoppable(status)", view);
        string stopView = view.Split("private async Task StopInterruptedVideoAsync()", StringSplitOptions.None)[1];
        Assert.Contains("review.StopAsync(OwnsReview, PaRuXServerController.TryReadReviewedCoreIdentity", stopView);
        Assert.Contains("MediaJobClient.ReadReviewedVideoJobAsync, MediaJobClient.StopReviewedVideoJobAsync, lifetime.Token", stopView);
        Assert.Contains("var result = CreateVideoJobReview.StopResult.NotSent;", stopView);
        Assert.Contains("if (review.StopAttempted) result = CreateVideoJobReview.StopResult.Unconfirmed;", stopView);
        Assert.Contains("Cancellation was requested. Check this job to confirm whether it stopped.", stopView);
        Assert.DoesNotContain("Core confirmed cancellation", stopView);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MediaJobClient.cs"));
        string stopClient = client.Split("internal static async Task<bool> StopReviewedVideoJobAsync", StringSplitOptions.None)[1]
            .Split("public async Task<(MediaJobStatus? Job, bool Reachable)>", StringSplitOptions.None)[0];
        Assert.Contains("TryReadReviewedCoreIdentity() != core", stopClient);
        Assert.Contains("SendReviewedStatusAsync(core, \"/api/v1/jobs/\" + id + \"/cancel\"", stopClient);
        Assert.Contains("HttpStatusCode.Accepted", stopClient);
        Assert.DoesNotContain("EnsureRunning", stopClient);

        string reviewed = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MediaCheckpointsClient.cs"));
        string transport = reviewed.Split("SendReviewedStatusAsync(", StringSplitOptions.None)[1]
            .Split("private static async Task<T> SendAsync", StringSplitOptions.None)[0];
        Assert.Contains("HttpMethod.Post, new Uri(identity.Endpoint, route)", transport);
        Assert.Contains("identity.OwnerToken", transport);
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead", transport);
        Assert.Contains("ExpectedPeerIdentity(identity.ProcessId, identity.ProcessStartUtcTicks, identity.ImagePath)", transport);
        Assert.Contains("endpoint.Port == identity.Endpoint.Port ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>()", transport);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", transport);
    }

}
