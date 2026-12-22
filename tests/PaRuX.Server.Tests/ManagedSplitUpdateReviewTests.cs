using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedSplitUpdateReviewTests
{
    private const string Repo = "fixture/whole-set";
    private const string Stem = "Fixture-Q4_K_M";
    private const string First = Stem + "-00001-of-00002.gguf";
    private const string Next = Stem + "-00002-of-00002.gguf";
    private const string Folder = "weights";
    private const string License = "mit";
    private static readonly string Older = new('a', 40);
    private static readonly string Newer = new('b', 40);
    private static readonly byte[] FirstBody = [1, 2, 3];
    private static readonly byte[] NextBody = [4, 5, 6, 7];
    private static readonly byte[] ChangedBody = [8, 9, 10, 11, 12];
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Theory]
    [InlineData("ordinary-offline", "local_verified")]
    [InlineData("ordinary-online", "local_verified")]
    [InlineData("corrupt-second", "selection_unavailable")]
    [InlineData("missing-second", "selection_unavailable")]
    [InlineData("rebound-second", "selection_unavailable")]
    [InlineData("unknown-manifest", "selection_unavailable")]
    [InlineData("wrong-first-digest", "selection_unavailable")]
    [InlineData("wrong-revision", "selection_unavailable")]
    [InlineData("wrong-entry", "selection_unavailable")]
    [InlineData("wrong-roster", "selection_unavailable")]
    [InlineData("too-large", "review_budget")]
    [InlineData("gaming", "gaming")]
    [InlineData("busy-transfer", "busy")]
    [InlineData("new-transfer", "busy")]
    [InlineData("busy-generation", "busy")]
    [InlineData("new-generation", "busy")]
    [InlineData("shared-online-review", "busy")]
    public async Task Local_split_verification_reads_existing_held_bytes_without_a_publisher(
        string scenario, string expected)
    {
        using var root = new Scratch();
        Publish(root.Path, First, FirstBody);
        Publish(root.Path, Next, NextBody);
        using var scoped = ModelDownloadService.UseModelsDirectoryForTests(root.Path);
        ModelDownloadService.ImportRepoIdsForBackup(new() { [First] = Repo, [Next] = Repo }, root.Path);
        using var noRequests = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected publisher read.")));
        var inventory = new ModelDownloadService(noRequests, noRequests);
        ManagedSplitUpdateReviewRequest exact = Assert.IsType<ManagedSplitUpdateReviewRequest>(
            ReviewedSplitUpdatePolicy.Capture(Assert.Single(inventory.ListManagedModelsForSplitUpdateReview())));
        var internet = new InternetSettingsService(System.IO.Path.Combine(root.Path, "test-internet"));
        internet.SetEnabled(scenario is "ordinary-online" or "shared-online-review");

        string nextPath = System.IO.Path.Combine(root.Path, Next);
        DateTime stamp = File.GetLastWriteTimeUtc(nextPath);
        if (scenario == "corrupt-second")
        {
            File.WriteAllBytes(nextPath, [9, 9, 9, 9]);
            File.SetLastWriteTimeUtc(nextPath, stamp);
        }
        if (scenario == "rebound-second")
        {
            Publish(root.Path, Next, [9, 9, 9, 9]);
            File.SetLastWriteTimeUtc(nextPath, stamp);
            var rebound = ModelDownloadProvenanceManifestStore.Get(root.Path, Next)!;
            rebound.FileLastWriteUtc = stamp;
            ModelDownloadProvenanceManifestStore.Upsert(root.Path, Next, rebound);
        }
        if (scenario == "missing-second") File.Delete(nextPath);
        if (scenario == "unknown-manifest") ModelDownloadProvenanceManifestStore.Remove(root.Path, Next);
        exact = scenario switch
        {
            "wrong-first-digest" => exact with { FirstPartSha256 = new('d',64) },
            "wrong-revision" => exact with { InstalledRevision = Newer },
            "wrong-entry" => exact with { FileName = Next },
            "wrong-roster" => exact with { InstalledSetFingerprint = new('d',64) },
            "too-large" => exact with { InstalledTotalBytes = ManagedSplitLocalReview.MaximumReviewBytes + 1 },
            _ => exact
        };
        var tracker = new GenerationActivityTracker();
        using var activeInference = scenario == "busy-generation" ? tracker.Begin() : null;
        IDisposable? newInference = null;
        int reads = 0, publisherCalls = 0;
        var publisherEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ModelDownloadPlan> Publisher(string repo, string stem, string folder, int parts,
            RuntimeDependencyInternetAdmission epoch, CancellationToken token)
        {
            Interlocked.Increment(ref publisherCalls);
            if (scenario != "shared-online-review") throw new InvalidOperationException("Never fetch metadata from a local check.");
            publisherEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("fixture must cancel");
        }
        bool Transfer()
        {
            int read = Interlocked.Increment(ref reads);
            if (scenario == "new-generation" && read == 4) newInference = tracker.Begin();
            return scenario == "busy-transfer" || scenario == "new-transfer" && read >= 4;
        }
        var service = new ManagedSplitUpdateReviewService(root.Path, internet, Publisher,
            () => scenario == "gaming", Transfer, tracker);
        using var stopOnline = new CancellationTokenSource();
        Task<ManagedSplitUpdateReview>? online = null;
        if (scenario == "shared-online-review")
        {
            online = service.ReadAsync(exact, stopOnline.Token);
            await publisherEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        string[] FileSnapshot() => Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(path => System.IO.Path.GetRelativePath(root.Path,path)
                + ":" + Convert.ToHexString(File.ReadAllBytes(path))).ToArray();
        string[] before = FileSnapshot();
        var requested = DateTimeOffset.UtcNow;
        ManagedSplitLocalReview local = await service.ReadLocalAsync(exact, CancellationToken.None);
        var received = DateTimeOffset.UtcNow;
        try
        {
            Assert.Equal(expected, local.Status);
            Assert.Equal(exact, local.Reviewed);
            Assert.Equal(expected == "local_verified", local.VerifiedUtc is not null);
            Assert.True(ReviewedSplitUpdatePolicy.Matches(exact, local, requested, received));
            Assert.Equal(online is null ? 0 : 1, publisherCalls);
            Assert.Equal(before, FileSnapshot());
        }
        finally
        {
            newInference?.Dispose();
            if (online is not null)
            {
                stopOnline.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => online);
            }
        }
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("unavailable", true)]
    [InlineData("budget", true)]
    [InlineData("stale", false)]
    [InlineData("future", false)]
    [InlineData("non-utc", false)]
    [InlineData("wrong-roster", false)]
    [InlineData("no-observation", false)]
    [InlineData("publisher-status", false)]
    [InlineData("refusal-with-observation", false)]
    [InlineData("inconsistent-clock", false)]
    public void Local_status_is_bounded_to_the_exact_request_and_the_current_read_window(string scenario, bool accepted)
    {
        var request = new ManagedSplitUpdateReviewRequest(First, Repo, Older, Sha(FirstBody), License,
            FirstBody.Length + NextBody.Length, 2, new string('b', 64));
        var now = new DateTimeOffset(2026, 12, 12, 11, 0, 0, TimeSpan.Zero);
        ManagedSplitLocalReview response = scenario switch
        {
            "unavailable" => new(request, "selection_unavailable"),
            "budget" => new(request, "review_budget"),
            "stale" => new(request, "local_verified", now.AddSeconds(-2)),
            "future" => new(request, "local_verified", now.AddSeconds(2)),
            "non-utc" => new(request, "local_verified", now.ToOffset(TimeSpan.FromHours(1))),
            "wrong-roster" => new(request with { InstalledSetFingerprint = new string('d', 64) }, "local_verified", now),
            "no-observation" => new(request, "local_verified"),
            "publisher-status" => new(request, "unchanged"),
            "refusal-with-observation" => new(request, "selection_unavailable", now),
            _ => new(request, "local_verified", now)
        };
        Assert.Equal(accepted, ReviewedSplitUpdatePolicy.Matches(request, response,
            now.AddSeconds(-1), now.AddSeconds(scenario == "inconsistent-clock" ? -2 : 1)));
    }

    [Fact]
    public void Local_read_uses_the_same_owner_and_reviewed_core_fences_without_retry_or_mutation()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(System.IO.Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Source(params string[] path) => File.ReadAllText(System.IO.Path.Combine([root.FullName, "src", .. path]));
        string endpoints = Source("PaRuX.Server", "RuntimeHardwareEndpointExtensions.cs");
        int start = endpoints.IndexOf("app.MapPost(ManagedSplitUpdateReviewService.LocalRoute", StringComparison.Ordinal);
        int finish = endpoints.IndexOf("app.MapPost(\"/api/v1/updates/models/install\"", start, StringComparison.Ordinal);
        string route = endpoints[start..finish];
        Assert.Contains("if (!IsDesktopOwner(context)) return DesktopOnly();", route);
        Assert.Contains("context.Response.Headers.CacheControl = \"no-store\";", route);
        Assert.Contains("await splitReview.ReadLocalAsync(request, ct)", route);
        Assert.DoesNotContain("splitReview.ReadAsync", route);
        string client = Source("PaRuX.App", "Services", "ModelDownloadClient.cs");
        int readStart = client.IndexOf("Task<ManagedSplitLocalReview> ReadManagedSplitLocalAsync(", StringComparison.Ordinal);
        int readEnd = client.IndexOf("// Explicit Chat picker refresh", readStart, StringComparison.Ordinal);
        string read = client[readStart..readEnd];
        int dispatch = read.IndexOf("client.SendAsync(request, ct)", StringComparison.Ordinal);
        int first = read.IndexOf("RequireReviewedRecommendationCore(reviewedCore, ct)", StringComparison.Ordinal);
        int last = read.LastIndexOf("RequireReviewedRecommendationCore(reviewedCore, ct)", StringComparison.Ordinal);
        Assert.True(first >= 0 && first < dispatch && dispatch < last);
        Assert.Contains("ReadWholeReviewedReplyAsync<ManagedSplitLocalReview>", read);
        Assert.DoesNotContain("EnsureStarted", read);
        Assert.DoesNotContain("ReadManagedSplitUpdateAsync", read);
    }

    [Theory]
    [InlineData("changed", "changed", 2)]
    [InlineData("revision-only", "unchanged", 2)]
    [InlineData("same", "unchanged", 2)]
    [InlineData("same-revision-contradiction", "publisher_unavailable", 2)]
    [InlineData("tree-missing", "publisher_unavailable", 2)]
    [InlineData("missing-metadata", "publisher_layout_unavailable", 1)]
    [InlineData("partial-metadata", "publisher_unavailable", 1)]
    [InlineData("partial-tree", "publisher_unavailable", 2)]
    [InlineData("tree-count-conflict", "publisher_unavailable", 2)]
    [InlineData("tree-wrong-size", "publisher_unavailable", 2)]
    [InlineData("tree-wrong-sha", "publisher_unavailable", 2)]
    [InlineData("publisher-gated", "publisher_unavailable", 1)]
    [InlineData("publisher-restricted-license", "publisher_unavailable", 1)]
    [InlineData("local-changed-checksum", "selection_unavailable", 0)]
    [InlineData("local-other-license", "selection_unavailable", 0)]
    [InlineData("local-wrong-first-pin", "selection_unavailable", 0)]
    [InlineData("local-later-rebound", "selection_unavailable", 0)]
    [InlineData("local-revoked-after-publisher", "selection_unavailable", 2)]
    [InlineData("internet-off", "internet_unavailable", 0)]
    [InlineData("internet-retired", "internet_unavailable", 1)]
    [InlineData("gaming", "gaming", 0)]
    [InlineData("online-transfer-active", "busy", 0)]
    [InlineData("online-generation-active", "busy", 0)]
    [InlineData("online-transfer-in-publisher", "busy", 2)]
    [InlineData("online-short-generation-in-publisher", "busy", 2)]
    [InlineData("online-short-generation-and-epoch-retired", "internet_unavailable", 2)]
    public async Task Whole_set_review_uses_held_managed_files_and_only_anonymous_verified_metadata(
        string scenario, string state, int expectedRequests)
    {
        using var root = new Scratch();
        Publish(root.Path, First, FirstBody);
        Publish(root.Path, Next, NextBody, scenario == "local-other-license" ? "apache-2.0" : License);
        using var scoped = ModelDownloadService.UseModelsDirectoryForTests(root.Path);
        ModelDownloadService.ImportRepoIdsForBackup(new() { [First] = Repo, [Next] = Repo }, root.Path);
        using var noRequests = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected publisher read.")));
        var inventory = new ModelDownloadService(noRequests, noRequests);
        ManagedModelInfo row = Assert.Single(inventory.ListManagedModelsForSplitUpdateReview());
        ManagedSplitUpdateReviewRequest? displayed = ReviewedSplitUpdatePolicy.Capture(row);
        Assert.Null(ReviewedSplitUpdatePolicy.Capture(Assert.Single(inventory.ListManagedModels())));
        Assert.Equal(scenario != "local-other-license", displayed is not null);
        if (scenario == "local-later-rebound")
        {
            var next = System.IO.Path.Combine(root.Path, Next);
            DateTime stamp = File.GetLastWriteTimeUtc(next);
            Publish(root.Path, Next, [9, 9, 9, 9]);
            File.SetLastWriteTimeUtc(next, stamp);
            var rebound = ModelDownloadProvenanceManifestStore.Get(root.Path, Next)!;
            rebound.FileLastWriteUtc = stamp;
            ModelDownloadProvenanceManifestStore.Upsert(root.Path, Next, rebound);
            var current = Assert.IsType<ManagedSplitUpdateReviewRequest>(
                ReviewedSplitUpdatePolicy.Capture(Assert.Single(inventory.ListManagedModelsForSplitUpdateReview())));
            Assert.NotEqual(displayed!.InstalledSetFingerprint, current.InstalledSetFingerprint);
            Assert.Equal(displayed, current with { InstalledSetFingerprint = displayed.InstalledSetFingerprint });
        }
        if (scenario == "local-changed-checksum")
        {
            var next = System.IO.Path.Combine(root.Path, Next);
            DateTime stamp = File.GetLastWriteTimeUtc(next);
            File.WriteAllBytes(next, [9, 9, 9, 9]);
            File.SetLastWriteTimeUtc(next, stamp);
        }
        var internet = new InternetSettingsService(System.IO.Path.Combine(root.Path, "internet"));
        if (scenario != "internet-off") internet.SetEnabled(true);
        var tracker = new GenerationActivityTracker();
        using var activeInference = scenario == "online-generation-active" ? tracker.Begin() : null;
        bool transfer = scenario == "online-transfer-active";
        var handled = new List<string>();
        var handler = new Handler(async (request, ct) =>
        {
            await Task.Yield();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("huggingface.co", request.RequestUri!.Host);
            Assert.StartsWith("/api/models/" + Repo, request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            handled.Add(request.RequestUri.AbsolutePath);
            bool tree = request.RequestUri.AbsolutePath.Contains("/tree/", StringComparison.Ordinal);
            if (scenario == "internet-retired")
            {
                internet.SetEnabled(false);
                internet.SetEnabled(true);
            }
            if (tree && scenario == "online-transfer-in-publisher") transfer = true;
            if (tree && scenario is "online-short-generation-in-publisher" or "online-short-generation-and-epoch-retired")
            {
                using (tracker.Begin()) { } // Settled before the publisher callback returns.
                if (scenario == "online-short-generation-and-epoch-retired")
                {
                    internet.SetEnabled(false);
                    internet.SetEnabled(true);
                }
            }
            if (scenario == "local-revoked-after-publisher" && tree)
                ModelDownloadProvenanceManifestStore.Remove(root.Path, Next);
            byte[] newer = scenario is "changed" or "same-revision-contradiction" ? ChangedBody : NextBody;
            var rows = new[] { (First, FirstBody), (Next, newer) };
            if (scenario == (tree ? "tree-missing" : "missing-metadata")) rows = rows.Take(1).ToArray();
            if (tree && scenario == "tree-count-conflict")
                rows = [.. rows, (Stem + "-00001-of-00003.gguf", ChangedBody)];
            string PathFor(string name) => Folder + "/" + name;
            object body = tree
                ? rows.Select(r => new
                {
                    path = PathFor(r.Item1), type = "file", size = r.Item2.Length,
                    lfs = new { oid = scenario == "tree-wrong-sha" && r.Item1 == Next ? Sha(ChangedBody) : Sha(r.Item2),
                        size = scenario == "tree-wrong-size" && r.Item1 == Next ? r.Item2.Length + 1 : r.Item2.Length }
                }).ToArray()
                : new
                {
                    id = Repo, sha = scenario is "same" or "same-revision-contradiction" ? Older : Newer,
                    @private = false, gated = scenario == "publisher-gated", disabled = false, pipeline_tag = "text-generation",
                    tags = Array.Empty<string>(), cardData = new { license = scenario == "publisher-restricted-license" ? "other" : License },
                    siblings = rows.Select(r => new
                    { rfilename = PathFor(r.Item1), size = r.Item2.Length, lfs = new { oid = Sha(r.Item2), size = r.Item2.Length } })
                };
            var reply = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
            if (scenario == (tree ? "partial-tree" : "partial-metadata"))
                reply.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-3/500");
            return reply;
        });
        using var http = new HttpClient(handler);
        int readsOfSavedToken = 0;
        var models = new ModelDownloadService(http, http, hubTokenProvider: () => { ++readsOfSavedToken; return "synthetic-token"; });
        int initialTokenReads = readsOfSavedToken;
        var service = new ManagedSplitUpdateReviewService(root.Path, internet, models.ReadVerifiedManagedSplitPublisherAsync,
            () => scenario == "gaming", () => transfer, tracker);
        var selection = new ManagedSplitUpdateReviewRequest(First, Repo, Older,
            scenario == "local-wrong-first-pin" ? Sha(ChangedBody) : Sha(FirstBody), License,
            FirstBody.Length + NextBody.Length, 2, displayed?.InstalledSetFingerprint ?? new string('c', 64));
        var reply = await service.ReadAsync(selection, default);
        Assert.Equal(state, reply.Status);
        Assert.Equal(expectedRequests, handled.Count);
        Assert.Equal(initialTokenReads, readsOfSavedToken);
        Assert.Empty(models.List());
        Assert.True(ReviewedSplitUpdatePolicy.Matches(selection, reply));
        if (state is "changed" or "unchanged")
        {
            Assert.Equal(state == "changed" ? 1 : 0, reply.ChangedParts);
            Assert.Equal(state == "changed" ? 8 : 7, reply.PublisherTotalBytes);
        }
        else Assert.Null(reply.PublisherRevision);
    }

    [Fact]
    public void Desktop_preserves_exact_reply_and_does_not_render_partial_or_old_receipts()
    {
        var selection = new ManagedSplitUpdateReviewRequest(First, Repo, Older, Sha(FirstBody), License, 7, 2, new string('d', 64));
        var exact = new ManagedSplitUpdateReview(selection, "changed", Newer, License, 8, 1);
        Assert.True(ReviewedSplitUpdatePolicy.Matches(selection, exact));
        Assert.False(ReviewedSplitUpdatePolicy.Matches(selection with { FirstPartSha256 = Sha(NextBody) }, exact));
        Assert.False(ReviewedSplitUpdatePolicy.Matches(selection with { InstalledSetFingerprint = Sha(NextBody) }, exact));
        Assert.False(ReviewedSplitUpdatePolicy.Matches(selection, exact with { ChangedParts = 3 }));
        Assert.False(ReviewedSplitUpdatePolicy.Matches(selection, exact with { PublisherRevision = Older }));
        Assert.False(ReviewedSplitUpdatePolicy.Matches(selection, exact with { Status = "busy" }));
        Assert.False(ReviewedSplitUpdatePolicy.Matches(selection, exact with { PublisherTotalBytes = null }));
    }

    [Theory]
    [InlineData("second-missing", true)]
    [InlineData("first-missing", true)]
    [InlineData("untracked", false)]
    [InlineData("wrong-license", false)]
    [InlineData("changed-sibling", false)]
    [InlineData("occupied-directory", false)]
    public void Missing_recorded_shards_are_separate_advisory_rows_only_for_opted_in_review(string scenario, bool visible)
    {
        using var root = new Scratch();
        Publish(root.Path, First, FirstBody);
        if (scenario != "untracked")
            Publish(root.Path, Next, NextBody, scenario == "wrong-license" ? "apache-2.0" : License);
        using var scoped = ModelDownloadService.UseModelsDirectoryForTests(root.Path);
        using var noRequests = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("No network requested.")));
        var inventory = new ModelDownloadService(noRequests, noRequests);
        if (scenario == "first-missing")
            File.Delete(Path.Combine(root.Path, First));
        else
            File.Delete(Path.Combine(root.Path, Next));
        if (scenario == "changed-sibling")
            File.AppendAllText(Path.Combine(root.Path, First), "size changed");
        if (scenario == "occupied-directory")
            Directory.CreateDirectory(Path.Combine(root.Path, Next));

        Assert.Empty(inventory.ListManagedModels());
        Assert.Empty(inventory.ListManagedModelsForSplitUpdateReview());
        var reviewed = inventory.ListManagedModelsForSplitUpdateReview(includeMissingSummaries: true);
        if (!visible) { Assert.Empty(reviewed); return; }
        var advisory = Assert.Single(reviewed);
        Assert.Equal(new ManagedSplitMissingReview(Stem, 2, 1), ReviewedSplitUpdatePolicy.CaptureMissing(advisory));
        Assert.Null(ReviewedSplitUpdatePolicy.Capture(advisory));
        Assert.Empty(advisory.FilePath);
        Assert.Empty(advisory.FileName);
        Assert.Null(advisory.RepoId);
        Assert.Null(advisory.Provenance);
        Assert.Null(advisory.SplitSet);
    }

    [Fact]
    public void Partial_model_advice_rejects_mixed_invalid_and_path_bearing_responses()
    {
        var summary = new ManagedModelInfo { MissingSplitUpdateReview = new(Stem, 2, 1) };
        Assert.NotNull(ReviewedSplitUpdatePolicy.CaptureMissing(summary));
        summary.FilePath = "unexpected-path";
        Assert.Null(ReviewedSplitUpdatePolicy.CaptureMissing(summary));
        summary.FilePath = "";
        summary.MissingSplitUpdateReview = new("bad/leaf", 2, 1);
        Assert.Null(ReviewedSplitUpdatePolicy.CaptureMissing(summary));
        summary.MissingSplitUpdateReview = new(Stem, 2, 2);
        Assert.Null(ReviewedSplitUpdatePolicy.CaptureMissing(summary));
        summary.MissingSplitUpdateReview = null; // Legacy response: no positive missing-set evidence.
        Assert.Null(ReviewedSplitUpdatePolicy.CaptureMissing(summary));
    }

    private static void Publish(string root, string name, byte[] bytes, string license = License)
    {
        string path = System.IO.Path.Combine(root, name);
        File.WriteAllBytes(path, bytes);
        DateTime now = DateTime.UtcNow;
        ModelDownloadProvenanceManifestStore.Upsert(root, name, new()
        {
            RepoId = Repo, Revision = Older, RepoFilePath = Folder + "/" + name,
            ModelCardUrl = $"https://huggingface.co/{Repo}/tree/{Older}",
            PinnedSourceUrl = $"https://huggingface.co/{Repo}/resolve/{Older}/{Folder}/{name}",
            SizeBytes = bytes.Length, FileLastWriteUtc = File.GetLastWriteTimeUtc(path),
            CompletedUtc = now, MetadataObservedUtc = now, LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared,
            PublisherDeclaredLicense = license, IntegrityStatus = "verified", ExpectedSha256 = Sha(bytes), ComputedSha256 = Sha(bytes)
        });
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class Scratch : IDisposable
    {
        internal readonly string Path = Directory.CreateTempSubdirectory("parux-whole-check-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
