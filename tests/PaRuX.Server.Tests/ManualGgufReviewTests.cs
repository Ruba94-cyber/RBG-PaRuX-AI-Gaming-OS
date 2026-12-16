using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManualGgufReviewTests
{
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";
    private const string FileName = "manual-fixture.Q4_K_M.gguf";
    private static readonly byte[] Bytes = Encoding.ASCII.GetBytes("private in-memory fixture, not a model");
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant();

    [Fact]
    public async Task Public_metadata_review_transfers_auth_required_weights_with_original_grant_only()
    {
        using var qa = new Scenario();
        ManualGgufDownloadReview review = await qa.Review();
        Assert.Equal("other", review.PublisherDeclaredLicense);
        Assert.Equal("Fixture Terms", review.PublisherLicenseName);
        using var earlier = qa.Provider.HoldNextWeight();
        try
        {
            ManualGgufDownloadReceipt accepted = await qa.Start(ReviewRequest(review));
            Assert.Equal(review.ReviewId, accepted.ReviewId);
            ModelDownloadStatus first = Assert.Single(accepted.Jobs);
            await earlier.Entered.Task.WaitAsync(qa.Token);
            Assert.Equal(0, qa.Provider.TreeRequests);
            Assert.Equal(0, qa.Provider.MetadataWithCredential);
            Assert.Equal(1, qa.Provider.AuthorizedWeightGets);
            qa.Internet.SetEnabled(false);
            qa.Internet.SetEnabled(true);
            await earlier.Cancelled.Task.WaitAsync(qa.Token);
            Assert.True((await qa.WaitFor(first.Id)).RequiresGgufPlanReview);
            Assert.False(File.Exists(Path.Combine(qa.Root, FileName)));

            ManualGgufDownloadReview second = await qa.Review();
            ModelDownloadStatus fresh = Assert.Single((await qa.Start(ReviewRequest(second))).Jobs);
            Assert.NotEqual(first.Id, fresh.Id);
            Assert.Equal("completed", (await qa.WaitFor(fresh.Id)).Status);
            Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(qa.Root, FileName)));
            Assert.Equal("other", ModelDownloadProvenanceManifestStore.Get(qa.Root, FileName)!.PublisherDeclaredLicense);
            ManualGgufDownloadReview installed = await qa.Review();
            Assert.Empty((await qa.Start(ReviewRequest(installed))).Jobs);
            Assert.Equal(2, qa.Provider.AuthorizedWeightGets);
        }
        finally { qa.CancelActive(); }
    }

    [Theory]
    [InlineData(nameof(ReviewProvider.License))]
    [InlineData(nameof(ReviewProvider.LicenseName))]
    [InlineData(nameof(ReviewProvider.LicenseLink))]
    [InlineData("clientLicence")]
    [InlineData("clientRoster")]
    [InlineData("missingRoster")]
    public async Task Changed_or_inconsistent_review_never_queues_and_cannot_be_replayed(string variation)
    {
        using var qa = new Scenario();
        ManualGgufDownloadReview review = await qa.Review();
        ModelDownloadPlanRequest request = ReviewRequest(review);
        switch (variation)
        {
            case nameof(ReviewProvider.License): qa.Provider.License = "mit"; break;
            case nameof(ReviewProvider.LicenseName): qa.Provider.LicenseName = "Changed Terms"; break;
            case nameof(ReviewProvider.LicenseLink): qa.Provider.LicenseLink = "/different"; break;
            case "clientLicence": request.LicenseEvidence!.PublisherDeclaredLicense = "meta-llama"; break;
            case "clientRoster": request.ExpectedPublisherFiles![0].Sha256 = new string('b', 64); break;
            case "missingRoster": request.ExpectedPublisherFiles = null; break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => qa.Start(request));
        qa.Provider.License = "other";
        qa.Provider.LicenseName = "Fixture Terms";
        qa.Provider.LicenseLink = "/terms";
        await Assert.ThrowsAsync<InvalidOperationException>(() => qa.Start(ReviewRequest(review)));
        Assert.Empty(qa.Service.List());
        Assert.Equal(0, qa.Provider.WeightHeads);
    }

    [Fact]
    public async Task Turning_off_then_on_retires_unsubmitted_review_before_any_provider_contact()
    {
        using var qa = new Scenario();
        ManualGgufDownloadReview review = await qa.Review();
        qa.Internet.SetEnabled(false);
        qa.Internet.SetEnabled(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => qa.Start(ReviewRequest(review)));
        Assert.Equal(1, qa.Provider.MetadataReads);
        Assert.Equal(0, qa.Provider.WeightHeads);
        Assert.Empty(qa.Service.List());
    }

    [Theory]
    [InlineData("private-response")]
    [InlineData("private-flag")]
    [InlineData("duplicate-licence")]
    [InlineData("aliased-licence")]
    [InlineData("malformed-licence")]
    public async Task Unavailable_or_ambiguous_public_licence_is_not_a_review(string variation)
    {
        using var qa = new Scenario();
        qa.Provider.Variation = variation;
        await Assert.ThrowsAsync<InvalidDataException>(() => qa.Review());
        Assert.Equal(1, qa.Provider.MetadataReads);
        Assert.Equal(0, qa.Provider.MetadataWithCredential);
        Assert.Equal(0, qa.Provider.WeightHeads);
        Assert.Empty(qa.Service.List());
    }

    [Fact]
    public async Task A_new_review_cannot_adopt_an_in_flight_result_from_a_different_review()
    {
        using var qa = new Scenario();
        using var held = qa.Provider.HoldNextWeight();
        try
        {
            ModelDownloadStatus original = Assert.Single((await qa.Start(ReviewRequest(await qa.Review()))).Jobs);
            await held.Entered.Task.WaitAsync(qa.Token);
            ManualGgufDownloadReview another = await qa.Review();
            await Assert.ThrowsAsync<InvalidOperationException>(() => qa.Start(ReviewRequest(another)));
            Assert.Equal(original.Id, Assert.Single(qa.Service.List()).Id);
            Assert.Equal(1, qa.Provider.AuthorizedWeightGets);
        }
        finally { qa.CancelActive(); }
    }

    [Fact]
    public async Task Capacity_eviction_cannot_be_reused_as_a_review()
    {
        using var qa = new Scenario();
        ManualGgufDownloadReview oldest = await qa.Review();
        for (int i = 0; i < 32; ++i) _ = await qa.Review();
        await Assert.ThrowsAsync<InvalidOperationException>(() => qa.Start(ReviewRequest(oldest)));
        Assert.Equal(33, qa.Provider.MetadataReads);
        Assert.Empty(qa.Service.List());
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("caller")]
    [InlineData("epoch")]
    public async Task Stalled_public_listing_body_obeys_one_deadline_and_preserves_cancellation_cause(string cause)
    {
        using var qa = new Scenario(listingBudget: cause == "deadline" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(qa.Token);
        using var body = qa.Provider.HoldNextListingBody();
        Task<ManualGgufDownloadReview> pending = qa.Review(caller.Token);
        await body.Entered.Task.WaitAsync(qa.Token);
        if (cause == "caller") caller.Cancel();
        if (cause == "epoch") qa.Internet.SetEnabled(false);
        if (cause == "deadline")
        {
            InvalidDataException timeout = await Assert.ThrowsAsync<InvalidDataException>(() => pending.WaitAsync(qa.Token));
            Assert.Contains("Public publisher metadata", timeout.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(qa.Internet.GetEnabled());
            Assert.False(caller.IsCancellationRequested);
        }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(qa.Token));
        await body.Cancelled.Task.WaitAsync(qa.Token);
        Assert.Equal(0, qa.Provider.WeightHeads);
        Assert.Empty(qa.Service.List());
    }

    [Fact]
    public async Task A_review_that_expires_during_preflight_cannot_publish_its_first_job()
    {
        var clock = new TestClock();
        using var qa = new Scenario(clock: clock);
        using var head = qa.Provider.HoldNextWeightHead();
        ManualGgufDownloadReview review = await qa.Review();
        Task<ManualGgufDownloadReceipt> pending = qa.Start(ReviewRequest(review));
        await head.Entered.Task.WaitAsync(qa.Token);
        clock.Advance(TimeSpan.FromMinutes(11));
        head.Continue.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(qa.Token));
        Assert.Equal(1, qa.Provider.WeightHeads);
        Assert.Equal(0, qa.Provider.AuthorizedWeightGets);
        Assert.Empty(qa.Service.List());
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        internal void Advance(TimeSpan by) => Interlocked.Add(ref _timestamp, by.Ticks);
    }

    private static ModelDownloadPlanRequest ReviewRequest(ManualGgufDownloadReview review) => new()
    {
        RepoId = review.Plan.RepoId, Quantization = review.Plan.Quantization, Revision = review.Plan.Revision,
        SetName = review.Plan.SetName, Directory = review.Plan.Directory, PartCount = review.Plan.PartCount,
        ExpectedPublisherFiles = [new() { Path = FileName, Sha256 = Digest, SizeBytes = Bytes.Length }],
        ManualReviewId = review.ReviewId,
        LicenseEvidence = new()
        {
            MetadataObservedUtc = review.MetadataObservedUtc,
            MetadataStatus = ModelLicenseMetadataStatus.Declared,
            PublisherDeclaredLicense = review.PublisherDeclaredLicense,
            ReviewRequired = true,
            ReviewAcknowledged = true,
            ReviewAcknowledgedUtc = DateTime.UtcNow
        }
    };

    private sealed class Scenario : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "parux-manual-review-" + Guid.NewGuid().ToString("N"));
        internal readonly ReviewProvider Provider = new();
        internal readonly ModelDownloadService Service;
        internal readonly InternetSettingsService Internet;
        private readonly HttpClient _client;
        private readonly IDisposable _library;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(12));

        internal Scenario(TimeSpan? listingBudget = null, TimeProvider? clock = null)
        {
            Directory.CreateDirectory(Root);
            _library = ModelDownloadService.UseModelsDirectoryForTests(Root);
            _client = new HttpClient(Provider);
            Service = new ModelDownloadService(_client, _client, hubTokenProvider: () => "inert-fixture-token")
            {
                ManualPublicListingDeadline = listingBudget ?? TimeSpan.FromSeconds(8),
                ManualReviewClock = clock ?? TimeProvider.System
            };
            Internet = new InternetSettingsService(Path.Combine(Root, "internet"));
            Internet.SetEnabled(true);
        }

        internal CancellationToken Token => _deadline.Token;

        internal async Task<ManualGgufDownloadReview> Review(CancellationToken caller = default)
        {
            var grant = RuntimeDependencyInternetAdmission.Capture(Internet)!;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(Token, caller, grant.Epoch);
            return await Service.ReviewManualGgufDownloadAsync("fixture/chat", "Q4_K_M", null, null, null, grant, request.Token);
        }

        internal Task<ManualGgufDownloadReceipt> Start(ModelDownloadPlanRequest request) =>
            Service.StartExactManualGgufDownloadAsync(request, Token);

        internal async Task<ModelDownloadStatus> WaitFor(string id)
        {
            while (true)
            {
                if (Service.Get(id) is { } result && result.Status is "failed" or "completed" or "cancelled") return result;
                await Task.Delay(20, Token);
            }
        }

        internal void CancelActive()
        {
            foreach (ModelDownloadStatus status in Service.List())
                if (status.Status is "queued" or "downloading" or "retrying" or "paused") Service.Cancel(status.Id);
        }

        public void Dispose()
        {
            CancelActive();
            _deadline.Dispose();
            _client.Dispose();
            _library.Dispose();
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class HeldWeight : IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Continue.TrySetResult();
    }

    private sealed class ReviewProvider : HttpMessageHandler
    {
        private HeldWeight? _hold;
        private HeldWeight? _listingBody;
        private HeldWeight? _head;

        internal int MetadataReads, MetadataWithCredential, TreeRequests, WeightHeads, AuthorizedWeightGets;
        internal string? Variation;
        internal string License = "other", LicenseName = "Fixture Terms", LicenseLink = "/terms";

        internal HeldWeight HoldNextWeight()
        {
            var held = new HeldWeight();
            Interlocked.Exchange(ref _hold, held);
            return held;
        }

        internal HeldWeight HoldNextListingBody()
        {
            var held = new HeldWeight();
            Interlocked.Exchange(ref _listingBody, held);
            return held;
        }

        internal HeldWeight HoldNextWeightHead()
        {
            var held = new HeldWeight();
            Interlocked.Exchange(ref _head, held);
            return held;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/models/fixture/chat" && req.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref MetadataReads);
                if (req.Headers.Authorization != null || req.Headers.Contains("Cookie")) Interlocked.Increment(ref MetadataWithCredential);
                if (Variation == "private-response") return new(HttpStatusCode.Unauthorized);
                var card = $"{{\"license\":{JsonSerializer.Serialize(License)},\"license_name\":{JsonSerializer.Serialize(LicenseName)},\"license_link\":{JsonSerializer.Serialize(LicenseLink)}}}";
                if (Variation == "duplicate-licence") card = "{\"license\":\"mit\",\"license\":\"other\"}";
                if (Variation == "aliased-licence") card = "{\"license\":\"mit\",\"License\":\"other\"}";
                if (Variation == "malformed-licence") card = "{\"license\":[\"mit\",7]}";
                string privateFlag = Variation == "private-flag" ? "true" : "false";
                string listing = $"{{\"id\":\"fixture/chat\",\"private\":{privateFlag},\"sha\":\"{Revision}\",\"gated\":\"manual\",\"cardData\":{card},\"siblings\":[{{\"rfilename\":\"{FileName}\",\"lfs\":{{\"size\":{Bytes.Length},\"oid\":\"{Digest}\"}}}}]}}";
                return new(HttpStatusCode.OK)
                {
                    Content = Interlocked.Exchange(ref _listingBody, null) is { } heldBody
                        ? new StreamContent(new HeldListingStream(Encoding.UTF8.GetBytes(listing), heldBody))
                        : new StringContent(listing, Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/models/fixture/chat/tree/" + Revision)
            {
                Interlocked.Increment(ref TreeRequests);
                return new(HttpStatusCode.NotFound);
            }
            if (path != "/fixture/chat/resolve/" + Revision + "/" + FileName
                || req.Headers.Authorization?.Parameter != "inert-fixture-token")
                return new(HttpStatusCode.Forbidden);
            if (req.Method == HttpMethod.Head)
            {
                Interlocked.Increment(ref WeightHeads);
                if (Interlocked.Exchange(ref _head, null) is { } heldHead)
                {
                    heldHead.Entered.TrySetResult();
                    await heldHead.Continue.Task.WaitAsync(ct);
                }
                return new(HttpStatusCode.OK);
            }
            Interlocked.Increment(ref AuthorizedWeightGets);
            if (Interlocked.Exchange(ref _hold, null) is { } held)
            {
                held.Entered.TrySetResult();
                try { await held.Continue.Task.WaitAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                { held.Cancelled.TrySetResult(); throw; }
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) };
        }
    }
    private sealed class HeldListingStream(byte[] listing, HeldWeight held) : MemoryStream(listing)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            held.Entered.TrySetResult();
            try { await held.Continue.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { held.Cancelled.TrySetResult(); throw; }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

}
