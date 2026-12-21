using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedDocumentIndexAdmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-index-review-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Only_one_claim_of_the_review_is_accepted_and_a_stopped_run_cannot_replay_it()
    {
        using Rig rig = CreateRig();
        rig.Service.GamingActive = () => true;
        var review = Review(rig);
        ReviewedDocumentIndexReceipt?[] results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => rig.Service.StartReviewedFolderIndex(rig.Source.Id, review, default))));
        var accepted = Assert.Single(results.OfType<ReviewedDocumentIndexReceipt>());
        Assert.Equal(review.Registration, accepted.Registration);
        Assert.NotEqual(Guid.Empty, accepted.Revision);
        Assert.Null(rig.Service.ReviewFolderIndex(rig.Source.Id, rig.Service.Status(rig.Source.Id), default));
        Assert.True(rig.Service.CancelRun(rig.Source.Id, accepted.Revision));
        await WaitForStateAsync(rig, "cancelled");
        Assert.Null(rig.Service.Status(rig.Source.Id)?.ControlRevision);
        Assert.Null(rig.Service.StartReviewedFolderIndex(rig.Source.Id, review, default));

        rig.Service.GamingActive = () => false;
        var retry = Assert.IsType<ReviewedDocumentIndexReceipt>(rig.Service.StartReviewedFolderIndex(rig.Source.Id, Review(rig), default));
        Assert.NotEqual(accepted.Revision, retry.Revision);
        await WaitForStateAsync(rig, "done");
        Assert.Equal(1, rig.Index.Stats(rig.Source.Id).files);
    }

    [Fact]
    public async Task Identical_registry_restore_and_rebound_id_both_retire_prior_reviews()
    {
        using Rig rig = CreateRig();
        var original = Review(rig);
        rig.Registry.ReplaceSources([rig.Source]);
        Assert.Null(rig.Service.StartReviewedFolderIndex(rig.Source.Id, original, default));
        var afterReset = Review(rig);
        Assert.Equal(original.Registration, afterReset.Registration);
        Assert.NotEqual(original.StateStamp, afterReset.StateStamp);

        string other = Directory.CreateDirectory(Path.Combine(_root, "replacement")).FullName;
        File.WriteAllText(Path.Combine(other, "replacement.txt"), "A separate synthetic laboratory procedure.");
        rig.Registry.ReplaceSources([new RagSourceDto
        {
            Id = rig.Source.Id, FolderPath = other, AddedUtc = rig.Source.AddedUtc, Enabled = false
        }]);
        Assert.Null(rig.Service.StartReviewedFolderIndex(rig.Source.Id, afterReset, default));
        Assert.Null(rig.Service.Status(rig.Source.Id));

        var fresh = Review(rig);
        Assert.NotEqual(afterReset.Registration, fresh.Registration);
        Assert.NotNull(rig.Service.StartReviewedFolderIndex(rig.Source.Id, fresh, default));
        await WaitForStateAsync(rig, "done");
        // Disabled sources remain maintainable without enabling them for chat.
        Assert.False(Assert.Single(rig.Registry.ListSources()).Enabled);
        Assert.Equal(1, rig.Index.Stats(rig.Source.Id).files);
    }

    [Fact]
    public void Cancelled_or_mismatched_review_does_not_create_an_index_job()
    {
        using Rig rig = CreateRig();
        var reviewed = Review(rig);
        Assert.Null(rig.Service.StartReviewedFolderIndex(rig.Source.Id, reviewed with { StateStamp = new string('0', 64) }, default));
        Assert.Null(rig.Service.StartReviewedFolderIndex(rig.Source.Id, reviewed with { Registration = new string('a', 64) }, default));
        Assert.Null(rig.Service.StartReviewedFolderIndex(rig.Source.Id, reviewed with { StateStamp = null }, default));
        Assert.Null(rig.Service.StartReviewedFolderIndex("unknown", reviewed, default));
        Assert.Throws<OperationCanceledException>(() => rig.Service.StartReviewedFolderIndex(rig.Source.Id, reviewed, new CancellationToken(true)));
        Assert.Null(rig.Service.Status(rig.Source.Id));
    }

    [Theory]
    [InlineData("browser", true)]
    [InlineData("paired", true)]
    [InlineData("desktop", false)]
    [InlineData("desktop", true)]
    public async Task Only_attested_local_owner_status_projects_review_and_accepts_it(string principal, bool loopback)
    {
        using Rig rig = CreateRig();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(rig.Service);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items["PaRuXOwner"] = principal;
            http.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            await next();
        });
        KnowledgeReviewedDocumentIndexEndpoints.MapStart(app);
        app.MapGet("/fixture/status/{id}", KnowledgeReviewedDocumentIndexEndpoints.Status);
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var reviewReply = await client.GetAsync("/fixture/status/" + rig.Source.Id);
        Assert.Equal(HttpStatusCode.OK, reviewReply.StatusCode);
        Assert.True(reviewReply.Headers.CacheControl?.NoStore == true);
        string rawStatus = await reviewReply.Content.ReadAsStringAsync();
        Assert.DoesNotContain(rig.Source.FolderPath, rawStatus, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(rawStatus);
        bool isLocalOwner = principal == "desktop" && loopback;
        Assert.Equal(isLocalOwner, parsed.RootElement.TryGetProperty("indexReview", out var proof));

        // Denied principals have the exact legitimate witness through this fixture,
        // so rejection demonstrates the route authority, not a malformed request.
        var request = Review(rig);
        if (isLocalOwner)
        {
            Assert.Equal(request.Registration, proof.GetProperty("registration").GetString());
            Assert.Equal(request.StateStamp, proof.GetProperty("stateStamp").GetString());
        }

        string path = "/api/v1/knowledge/sources/" + rig.Source.Id + "/index-reviewed";
        using var start = await client.PostAsJsonAsync(path, request);
        Assert.Equal(isLocalOwner ? HttpStatusCode.Accepted : HttpStatusCode.Forbidden, start.StatusCode);
        if (!isLocalOwner)
        {
            Assert.Null(rig.Service.Status(rig.Source.Id));
            return;
        }
        Assert.True(start.Headers.CacheControl?.NoStore == true);
        var accepted = Assert.IsType<ReviewedDocumentIndexReceipt>(await start.Content.ReadFromJsonAsync<ReviewedDocumentIndexReceipt>());
        Assert.Equal(request.Registration, accepted.Registration);
        Assert.NotEqual(Guid.Empty, accepted.Revision);
        await WaitForStateAsync(rig, "done");
        using var replayed = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Conflict, replayed.StatusCode);
        Assert.True(replayed.Headers.CacheControl?.NoStore == true);
    }

    [Theory]
    [InlineData("browser", true, false)]
    [InlineData("paired", true, false)]
    [InlineData("desktop", false, false)]
    [InlineData("desktop", true, true)]
    public async Task Exact_completed_issues_are_read_only_owner_only_bounded_and_reset_bound(
        string principal, bool loopback, bool owner)
    {
        using Rig rig = CreateRig();
        for (int i = 0; i < 29; i++)
            File.WriteAllText(Path.Combine(rig.Source.FolderPath, "not-a-real-certificate-" + i + ".pem"), "PRIVATE-SYNTHETIC-ISSUE-FILE");
        ReviewedDocumentIndexProof initial = Review(rig);
        Assert.Null(rig.Service.ReviewFolderProblems(rig.Source.Id, initial, default));
        Assert.NotNull(rig.Service.StartReviewedFolderIndex(rig.Source.Id, initial, default));
        await WaitForStateAsync(rig, "done");
        ReviewedDocumentIndexProof completed = Review(rig);
        Assert.NotEqual(initial, completed);
        var savedStatus = rig.Service.Status(rig.Source.Id);
        var savedStats = rig.Index.Stats(rig.Source.Id);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(rig.Service);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items["PaRuXOwner"] = principal;
            http.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            await next();
        });
        KnowledgeReviewedDocumentIndexEndpoints.MapStart(app);
        app.MapGet("/fixture/status/{id}", KnowledgeReviewedDocumentIndexEndpoints.Status);
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var rawStatus = await client.GetAsync("/fixture/status/" + rig.Source.Id);
        using var status = JsonDocument.Parse(await rawStatus.Content.ReadAsStringAsync());
        Assert.Equal(owner, status.RootElement.TryGetProperty("canReviewIndexIssues", out _));

        string path = "/api/v1/knowledge/sources/" + rig.Source.Id + "/issues-reviewed";
        using var response = await client.PostAsJsonAsync(path, completed);
        Assert.Equal(owner ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        if (!owner) return;

        Assert.True(response.Headers.CacheControl?.NoStore == true);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(rig.Source.FolderPath, body);
        Assert.DoesNotContain("reason", body);
        Assert.DoesNotContain("PRIVATE-SYNTHETIC", body);
        Assert.DoesNotContain("not-a-real-certificate", body);
        var result = Assert.IsType<ReviewedDocumentIssues>(await response.Content.ReadFromJsonAsync<ReviewedDocumentIssues>());
        Assert.Equal(29, result.Total);
        Assert.Equal(ReviewedDocumentIssue.MaximumRows, result.Sample.Count);
        Assert.All(result.Sample, row => Assert.Equal(new ReviewedDocumentIssue(".", "skipped(policy)"), row));
        Assert.Same(savedStatus, rig.Service.Status(rig.Source.Id));
        Assert.Equal(savedStats, rig.Index.Stats(rig.Source.Id));
        Assert.Throws<OperationCanceledException>(() =>
            rig.Service.ReviewFolderProblems(rig.Source.Id, completed, new CancellationToken(true)));

        using var retired = await client.PostAsJsonAsync(path, initial);
        Assert.Equal(HttpStatusCode.Conflict, retired.StatusCode);
        rig.Registry.ReplaceSources([rig.Source]);
        using var reset = await client.PostAsJsonAsync(path, completed);
        Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
        Assert.Null(rig.Service.ReviewFolderProblems(rig.Source.Id, Review(rig), default));
    }

    [Fact]
    public async Task Unbound_or_cancelled_scan_never_inherits_a_completed_problem_witness()
    {
        using Rig rig = CreateRig();
        File.WriteAllText(Path.Combine(rig.Source.FolderPath, "not-a-real-certificate.pem"), "PRIVATE-SYNTHETIC-ISSUE-FILE");
        Assert.True(rig.Service.Start(rig.Source.Id));
        await WaitForStateAsync(rig, "done");
        var first = Review(rig);
        Assert.Equal(1, Assert.IsType<ReviewedDocumentIssues>(rig.Service.ReviewFolderProblems(rig.Source.Id, first, default)).Total);
        rig.Service.GamingActive = () => true;
        var active = Assert.IsType<ReviewedDocumentIndexReceipt>(rig.Service.StartReviewedFolderIndex(rig.Source.Id, first, default));
        Assert.Null(rig.Service.ReviewFolderProblems(rig.Source.Id, first, default));
        Assert.True(rig.Service.CancelRun(rig.Source.Id, active.Revision));
        await WaitForStateAsync(rig, "cancelled");
        Assert.Null(rig.Service.ReviewFolderProblems(rig.Source.Id, Review(rig), default));

        rig.Service.GamingActive = () => false;
        Assert.True(rig.Service.Start(rig.Source.Id));
        await WaitForStateAsync(rig, "done");
        var second = Review(rig);
        Assert.NotNull(rig.Service.ReviewFolderProblems(rig.Source.Id, second, default));
        var direct = await rig.Index.IndexFolderAsync(rig.Source.Id, rig.Source.FolderPath);
        Assert.Equal("done", direct.State);
        Assert.Null(rig.Service.ReviewFolderProblems(rig.Source.Id, second, default));
        Assert.Single(rig.Index.Problems(rig.Source.Id));
    }

    [Theory]
    [InlineData("root/../outside", "access", null)]
    [InlineData("C:/absolute", "failed", null)]
    [InlineData("//absolute", "failed", null)]
    [InlineData("root/scan\u202ereversed", "access", null)]
    [InlineData("folder\\input.txt", "partial", "folder/input.txt")]
    [InlineData("folder/.env", "skipped(policy)", ".")]
    public void Only_safe_relative_labels_are_projected(string path, string kind, string? expected)
    {
        Assert.Equal(expected, ReviewedDocumentIssue.SafeLabel(path, kind));
    }

    [Theory]
    [InlineData("desktop", true, true, false)]
    [InlineData("desktop", true, true, true)]
    [InlineData("desktop", false, false, false)]
    [InlineData("paired", true, false, false)]
    [InlineData("browser", true, false, false)]
    public async Task Run_control_is_owner_only_current_and_acknowledgement_is_not_a_terminal_state(
        string principal, bool loopback, bool owner, bool resetRegistration)
    {
        using Rig rig = CreateRig();
        rig.Service.GamingActive = () => true;
        var started = Assert.IsType<ReviewedDocumentIndexReceipt>(rig.Service.StartReviewedFolderIndex(rig.Source.Id, Review(rig), default));
        await WaitForStateAsync(rig, "paused");
        var observed = rig.Service.Status(rig.Source.Id);
        var proof = Assert.IsType<ReviewedDocumentIndexProof>(rig.Service.ReviewFolderControl(rig.Source.Id, observed, default));
        var request = new ReviewedDocumentIndexControl(proof, started.Revision, "resume");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(rig.Service);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items["PaRuXOwner"] = principal;
            http.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            await next();
        });
        KnowledgeReviewedDocumentIndexEndpoints.MapStart(app);
        app.MapGet("/fixture/status/{id}", KnowledgeReviewedDocumentIndexEndpoints.Status);
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var status = await client.GetAsync("/fixture/status/" + rig.Source.Id);
        using var parsed = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
        Assert.Equal(owner, parsed.RootElement.TryGetProperty("runControlReview", out _));
        if (resetRegistration) rig.Registry.ReplaceSources([rig.Source]);
        string path = "/api/v1/knowledge/sources/" + rig.Source.Id + "/control-reviewed";
        using var response = await client.PostAsJsonAsync(path, request);
        Assert.Equal(!owner ? HttpStatusCode.Forbidden : resetRegistration ? HttpStatusCode.Conflict
            : HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("paused", rig.Service.Status(rig.Source.Id)?.State);
        if (!owner || resetRegistration) return;
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        using var wrongRevision = await client.PostAsJsonAsync(path, request with { Revision = Guid.NewGuid(), Action = "stop" });
        Assert.Equal(HttpStatusCode.Conflict, wrongRevision.StatusCode);
        using var invalidPause = await client.PostAsJsonAsync(path, request with { Action = "pause" });
        Assert.Equal(HttpStatusCode.Conflict, invalidPause.StatusCode);
        using var stop = await client.PostAsJsonAsync(path, request with { Action = "stop" });
        Assert.Equal(HttpStatusCode.NoContent, stop.StatusCode);
        await WaitForStateAsync(rig, "cancelled");
        using var retired = await client.PostAsJsonAsync(path, request with { Action = "stop" });
        Assert.Equal(HttpStatusCode.Conflict, retired.StatusCode);
    }

    [Fact]
    public async Task CurrentRunningJobAcceptsPauseWithoutReplacingTheRun()
    {
        using Rig rig = CreateRig();
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Index.InitialHashReadForTests = _ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("The fixture did not release its own scan.");
        };
        var accepted = Assert.IsType<ReviewedDocumentIndexReceipt>(rig.Service.StartReviewedFolderIndex(rig.Source.Id, Review(rig), default));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var running = rig.Service.Status(rig.Source.Id);
            Assert.Equal("running", running?.State);
            var proof = Assert.IsType<ReviewedDocumentIndexProof>(rig.Service.ReviewFolderControl(rig.Source.Id, running, default));
            var pause = new ReviewedDocumentIndexControl(proof, accepted.Revision, "pause");
            Assert.True(rig.Service.ControlReviewedFolder(rig.Source.Id, pause, default));
            Assert.Equal(accepted.Revision, rig.Service.Status(rig.Source.Id)?.ControlRevision);
            Assert.True(rig.Service.ControlReviewedFolder(rig.Source.Id, pause with { Action = "stop" }, default));
            Assert.Null(rig.Service.ReviewFolderControl(rig.Source.Id, rig.Service.Status(rig.Source.Id), default));
        }
        finally { release.Set(); }
        await WaitForStateAsync(rig, "cancelled");
    }

    private static ReviewedDocumentIndexProof Review(Rig rig) => Assert.IsType<ReviewedDocumentIndexProof>(
        rig.Service.ReviewFolderIndex(rig.Source.Id, rig.Service.Status(rig.Source.Id), default));

    private Rig CreateRig()
    {
        string docs = Directory.CreateDirectory(Path.Combine(_root, "documents")).FullName;
        File.WriteAllText(Path.Combine(docs, "fixture.txt"), "A synthetic laboratory procedure for the index review fixture.");
        var registry = new RagStore(new EmbeddingService(Path.Combine(_root, "vectors")), Path.Combine(_root, "registry"));
        RagSourceDto source = registry.AddSource(docs);
        var index = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"), new KnowledgeIndexOptions { ThrottleMilliseconds = 0 });
        var service = new KnowledgeJobService(registry, new KnowledgeSettingsStore(Path.Combine(_root, "settings.json")),
            index: index, ocr: new UnavailableOcrEngine("fixture")) { GamingActive = () => false };
        return new Rig(service, index, registry, source);
    }

    private static async Task WaitForStateAsync(Rig rig, string state)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (rig.Service.Status(rig.Source.Id)?.State != state)
            await Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed record Rig(KnowledgeJobService Service, KnowledgeIndex Index, RagStore Registry, RagSourceDto Source) : IDisposable
    {
        public void Dispose() => Service.Dispose();
    }
}
