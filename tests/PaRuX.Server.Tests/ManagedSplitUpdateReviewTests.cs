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
            () => scenario == "gaming");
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
