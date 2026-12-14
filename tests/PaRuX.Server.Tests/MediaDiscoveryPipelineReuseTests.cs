using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryPipelineReuseTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "media-pipeline-reuse-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("image-to-image", 2)]
    [InlineData("text-to-video", 2)]
    [InlineData("text-classification", 1)]
    public async Task Changed_publisher_pipeline_with_same_commit_withdraws_old_image_offer(string newPipeline, int treeCalls)
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        Assert.Equal("image.generate", Assert.Single(store.Load().Candidates).Capability);

        provider.PublisherPipeline = newPipeline;
        now = Start.AddMinutes(2);
        await Refresh(service);
        Assert.Empty(store.Load().Candidates);
        Assert.Equal(treeCalls, provider.TreeCalls);
    }

    [Fact]
    public async Task Rejected_edit_review_cannot_suppress_a_corrected_generation_listing()
    {
        var provider = new Feed { PublisherPipeline = "image-to-image" };
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        Assert.Empty(store.Load().Candidates);
        Assert.Equal(1, provider.TreeCalls);

        provider.PublisherPipeline = "text-to-image";
        now = Start.AddMinutes(2);
        await Refresh(service);
        var selected = Assert.Single(store.Load().Candidates);
        Assert.Equal("image.generate", selected.Capability);
        Assert.Equal(now, selected.LastSeenUtc);
        Assert.Equal(Feed.FileSha, selected.Sha256);
        Assert.Equal(2, provider.TreeCalls);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Same_effective_pipeline_reuses_only_an_equivalent_declared_or_inferred_review(bool removeDeclaration, int treeCalls)
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);

        if (removeDeclaration) provider.PublisherPipeline = null;
        now = Start.AddMinutes(2);
        await Refresh(service);
        var selected = Assert.Single(store.Load().Candidates);
        Assert.Equal(now, selected.LastSeenUtc);
        Assert.Equal(Feed.FileSha, selected.Sha256);
        Assert.Equal(treeCalls, provider.TreeCalls);
    }

    [Fact]
    public async Task Exact_music_offer_is_withdrawn_when_publisher_no_longer_declares_music()
    {
        var provider = new Feed { IsMusic = true, PublisherPipeline = "text-to-audio" };
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        Assert.True(MusicDiscoveryOffer.IsEligible(Assert.Single(store.Load().Candidates)));

        provider.PublisherPipeline = "text-to-image";
        now = Start.AddMinutes(2);
        await Refresh(service);
        Assert.Empty(store.Load().Candidates);
        Assert.Equal(2, provider.TreeCalls);
    }

    [Fact]
    public async Task Budget_skipped_corrected_repo_cannot_keep_its_old_offer_or_poison_a_verified_sibling()
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);

        provider.PublisherPipeline = "image-to-image";
        provider.BudgetCrowd = true;
        now = Start.AddMinutes(2);
        await Refresh(service);
        Assert.Equal(1, provider.PrimaryTreeCalls);
        var independent = Assert.Single(store.Load().Candidates);
        Assert.Equal("fixture/independent", independent.RepoId);
        Assert.Equal(now, independent.LastSeenUtc);
        Assert.Equal(Feed.FileSha, independent.Sha256);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Omitted_rows_only_remain_historical_even_when_the_clock_repeats(bool repeatedClock)
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);

        var cache = store.Load();
        Assert.Single(cache.Candidates);
        // A later attempted refresh left a future cooldown after the clock rolled back.
        cache.LastAttemptUtc = Start.AddMinutes(3);
        store.Save(cache);
        provider.OmitPublisher = true;
        if (!repeatedClock) now = now.AddMinutes(2);
        await Refresh(service);
        var after = store.Load();
        Assert.Equal(now, after.LastSuccessUtc);
        if (repeatedClock) Assert.Empty(after.Candidates);
        else Assert.Equal(Start, Assert.Single(after.Candidates).LastSeenUtc);
    }

    [Fact]
    public async Task Matching_etags_reuse_the_same_pipeline_and_an_offline_refresh_keeps_the_last_success()
    {
        var provider = new Feed { UseEtag = true };
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        now = now.AddMinutes(2);
        await Refresh(service);
        Assert.Equal(1, provider.TreeCalls);
        Assert.True(provider.NotModified > 0);
        Assert.Equal(now, Assert.Single(store.Load().Candidates).LastSeenUtc);

        DateTime lastSuccess = now;
        now = now.AddMinutes(2);
        provider.Offline = true;
        Assert.Equal("offline_cached", (await service.RefreshAsync(force: true, default)).Outcome);
        var saved = store.Load();
        Assert.Equal(lastSuccess, saved.LastSuccessUtc);
        Assert.Equal(lastSuccess, Assert.Single(saved.Candidates).LastSeenUtc);
        Assert.Equal("offline", saved.LastErrorCode);
    }

    [Theory]
    [InlineData("http_403")]
    [InlineData("server_error")]
    public async Task Unreadable_card_does_not_make_a_current_offer_or_hide_an_independent_one(string error)
    {
        var provider = new Feed { IncludeIndependent = true, CardError = error };
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);

        var partial = await service.RefreshAsync(force: true, default);

        Assert.Equal("partial", partial.Outcome);
        Assert.Equal("model_card_unavailable", partial.ErrorCode);
        var saved = store.Load();
        Assert.Equal(now, saved.LastSuccessUtc);
        Assert.Null(saved.LastErrorCode);
        var independent = Assert.Single(saved.Candidates);
        Assert.Equal("fixture/independent", independent.RepoId);
        Assert.Equal(now, independent.LastSeenUtc);
        Assert.Equal("standard", independent.Lane);
        Assert.DoesNotContain(saved.Inspected, item => item.RepoId == "fixture/z-image");
        Assert.Equal(1, provider.PrimaryCardCalls);

        provider.CardError = null;
        provider.PrimaryCard = "This model is uncensored.";
        now = now.AddMinutes(2);
        await Refresh(service);
        var observed = Assert.Single(store.Load().Candidates, item => item.RepoId == "fixture/z-image");
        Assert.Equal("uncensored", observed.Lane);
        Assert.Equal(now, observed.LastSeenUtc);
        Assert.Equal(2, provider.PrimaryCardCalls);
    }

    [Fact]
    public async Task Reloaded_partial_batch_keeps_only_current_confirmed_offers_and_clears_after_full_review()
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        var old = store.Load();
        old.AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion - 1;
        store.Save(old);

        provider.CardError = "http_403";
        provider.IncludeIndependent = true;
        now = now.AddMinutes(2);
        Assert.Equal("partial", (await service.RefreshAsync(force: true, default)).Outcome);
        var partial = ReadSavedSnapshot(store);
        Assert.Equal("partial", partial.Status.Status);
        Assert.Equal(now, partial.Status.LastSuccess);
        Assert.Null(partial.Status.Error);
        Assert.True(MediaDiscoveryLive.IsCurrentDiscovery(partial.Status, now));
        Assert.Equal("partial", MediaDiscoveryLive.DescribeSnapshot(partial.Status, now, true).Status);
        Assert.Equal("offline_cached", MediaDiscoveryLive.DescribeSnapshot(partial.Status, now, false).Status);
        Assert.Equal("stale_cached", MediaDiscoveryLive.DescribeSnapshot(partial.Status, now.AddHours(25), true).Status);
        Assert.False(MediaDiscoveryLive.IsCurrentDiscovery(partial.Status, now.AddHours(25)));
        var offers = partial.Catalogue.VariantsFor("image.generate").Where(row =>
            MediaDiscoveryCatalogue.IsCurrentOffer(row.Variant, partial.Status.LastSuccess));
        Assert.Equal("fixture/independent", Assert.Single(offers).Variant.Repository);

        var screen = new MediaCatalogueResponse { DiscoveryStatus = partial.Status.Status, DiscoveryLastSuccessUtc = now };
        Assert.Contains("incomplete", PaRuX.Services.MediaHubPresenter.DiscoveryStatusLine(screen));
        Assert.Contains("incompleta", PaRuX.Services.MediaHubPresenter.DiscoveryStatusLine(screen, italian: true));

        DateTime successfulPartial = now;
        now = now.AddMinutes(2);
        provider.Offline = true;
        Assert.Equal("offline_cached", (await service.RefreshAsync(force: true, default)).Outcome);
        var failed = ReadSavedSnapshot(store);
        Assert.Equal("offline_cached", failed.Status.Status);
        Assert.Equal(successfulPartial, failed.Status.LastSuccess);
        Assert.False(MediaDiscoveryLive.IsCurrentDiscovery(failed.Status, now));

        now = now.AddMinutes(2);
        provider.Offline = false;
        provider.CardError = null;
        await Refresh(service);
        var complete = ReadSavedSnapshot(store);
        Assert.Equal("ok", complete.Status.Status);
        Assert.Equal(now, complete.Status.LastSuccess);
        Assert.Equal(3, provider.PrimaryCardCalls);
    }

    private MediaDiscoveryLive.Snapshot ReadSavedSnapshot(MediaDiscoveryStore store)
    {
        string? previous = MediaDiscoveryLive.DirectoryOverride;
        MediaDiscoveryLive.DirectoryOverride = _directory;
        try
        {
            MediaDiscoveryLive.Invalidate(store.FilePath);
            return MediaDiscoveryLive.ReadSnapshot();
        }
        finally { MediaDiscoveryLive.DirectoryOverride = previous; }
    }

    [Fact]
    public async Task Older_card_admission_cannot_be_renewed_without_rereading_its_pinned_card()
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        var old = store.Load();
        old.AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion - 1;
        store.Save(old);

        provider.CardError = "http_403";
        now = now.AddMinutes(2);
        var partial = await service.RefreshAsync(force: true, default);

        Assert.Equal("partial", partial.Outcome);
        Assert.Equal(2, provider.PrimaryCardCalls);
        var saved = store.Load();
        Assert.False(saved.HasCurrentAccessProof);
        Assert.Equal(Start, saved.LastSuccessUtc);
        Assert.Equal(Start, Assert.Single(saved.Candidates).LastSeenUtc);
        Assert.Equal("model_card_unavailable", saved.LastErrorCode);
        Assert.Equal(now + MediaDiscoveryService.FailureCooldown, saved.NextRefreshUtc);
        Assert.Empty(saved.Inspected);
    }

    [Fact]
    public async Task Skipped_older_inspection_cannot_become_current_after_an_independent_epoch_upgrade()
    {
        var provider = new Feed();
        var store = new MediaDiscoveryStore(_directory);
        DateTime now = Start;
        var service = Service(provider, store, () => now);
        await Refresh(service);
        var old = store.Load();
        old.AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion - 1;
        store.Save(old);

        provider.OmitPublisher = true;
        provider.IncludeIndependent = true;
        now = now.AddMinutes(2);
        await Refresh(service);
        var upgraded = store.Load();
        Assert.True(upgraded.HasCurrentAccessProof);
        Assert.Equal(Start, Assert.Single(upgraded.Candidates, c => c.RepoId == "fixture/z-image").LastSeenUtc);
        Assert.DoesNotContain(upgraded.Inspected, item => item.RepoId == "fixture/z-image");

        provider.OmitPublisher = false;
        provider.CardError = "http_403";
        now = now.AddMinutes(2);
        Assert.Equal("partial", (await service.RefreshAsync(force: true, default)).Outcome);
        Assert.Equal(Start, Assert.Single(store.Load().Candidates, c => c.RepoId == "fixture/z-image").LastSeenUtc);
        Assert.Equal(2, provider.PrimaryCardCalls);
    }

    [Fact]
    public async Task Explicit_lookup_reports_failed_card_as_incomplete_and_an_observed_missing_readme_as_a_match()
    {
        var provider = new Feed { CardError = "http_403" };
        var store = new MediaDiscoveryStore(_directory);
        var internet = new InternetSettingsService(_directory);
        internet.SetEnabled(true);
        var service = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, utcNow: () => Start,
            pause: (_, _) => Task.CompletedTask, internetSettings: internet);

        var partial = await service.SearchLiveDetailedAsync("z-image", default);

        Assert.Equal("search_incomplete", partial.Status);
        Assert.Empty(partial.Candidates);
        Assert.Empty(store.Load().Candidates);
        Assert.Equal(1, provider.PrimaryCardCalls);

        provider.CardError = null;
        var observed = await service.SearchLiveDetailedAsync("z-image", default);
        Assert.Equal("ok", observed.Status);
        var candidate = Assert.Single(observed.Candidates);
        Assert.Equal("standard", candidate.Lane);
        Assert.Equal(Feed.FileSha, candidate.Sha256);
        Assert.Equal(2, provider.PrimaryCardCalls);
    }

    private static MediaDiscoveryService Service(Feed feed, MediaDiscoveryStore store, Func<DateTime> clock) =>
        new(feed, store, MediaCompanionRegistry.Shipped, utcNow: clock, pause: (_, _) => Task.CompletedTask);

    private static async Task Refresh(MediaDiscoveryService service) =>
        Assert.Equal("ok", (await service.RefreshAsync(force: true, default)).Outcome);

    private sealed class Feed : IMediaDiscoveryProvider
    {
        internal static readonly string FileSha = new('b', 64);
        private static readonly string Revision = new('a', 40);
        private const long Size = 4L * 1024 * 1024 * 1024;
        internal string? PublisherPipeline = "text-to-image";
        internal bool IsMusic, BudgetCrowd, OmitPublisher, UseEtag, Offline, IncludeIndependent;
        internal string? CardError, PrimaryCard;
        internal int PrimaryCardCalls;
        internal int TreeCalls, PrimaryTreeCalls, NotModified;
        private const string Etag = "\"feed-v1\"";

        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? etag, CancellationToken ct)
        {
            if (Offline) throw new MediaDiscoveryFetchException("offline");
            if (UseEtag && etag == Etag)
            {
                NotModified++;
                return Task.FromResult(new MediaSearchPage(true, Etag, []));
            }
            var repos = new List<MediaRepoSummary>();
            string feedPipeline = IsMusic ? "text-to-audio" : "text-to-image";
            if (!OmitPublisher && (query.PipelineTag == feedPipeline || (query.PipelineTag.Length == 0 && query.Search is not null)))
                repos.Add(Repo(IsMusic ? MusicDiscoveryOffer.PublisherRepository : "fixture/z-image", PublisherPipeline, 10));
            if (IncludeIndependent && query.PipelineTag == "text-to-image")
                repos.Add(Repo("fixture/independent", query.PipelineTag, 100));
            if (BudgetCrowd && query.PipelineTag is "text-to-image" or "image-to-image" or "text-to-video")
            {
                for (int i = 0; i < MediaDiscoveryService.MaxRepositoryInspections; i++)
                    repos.Add(Repo($"fixture/{query.PipelineTag}-{i}", query.PipelineTag, 1000 - i));
                if (query.PipelineTag == "text-to-image")
                    repos.Add(Repo("fixture/independent", query.PipelineTag, 10_000));
            }
            return Task.FromResult(new MediaSearchPage(false, UseEtag ? Etag : null, repos));
        }

        private static MediaRepoSummary Repo(string id, string? pipeline, long popularity) => new()
        {
            Id = id, Sha = Revision, License = "apache-2.0", Gated = "false",
            PipelineTag = pipeline, Downloads = popularity
        };

        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
        {
            Assert.Equal(Revision, revision);
            TreeCalls++;
            if (repoId is "fixture/z-image" or MusicDiscoveryOffer.PublisherRepository) PrimaryTreeCalls++;
            else if (repoId != "fixture/independent") return Task.FromResult<IReadOnlyList<MediaRepoFile>>([]);
            return Task.FromResult<IReadOnlyList<MediaRepoFile>>(IsMusic
                ? [new(MusicWorkflow.RepositoryPath, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256)]
                : [new(repoId == "fixture/independent" ? "fixture/independent_bf16.safetensors" : "fixture/image_bf16.safetensors", Size, FileSha)]);
        }

        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct)
        {
            Assert.Equal(Revision, revision);
            if (repoId != "fixture/z-image") return Task.FromResult<string?>(null);
            Interlocked.Increment(ref PrimaryCardCalls);
            if (CardError is { } error) throw new MediaDiscoveryFetchException(error);
            return Task.FromResult(PrimaryCard);
        }

        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct)
        {
            // Five actual family signature names; no model content, network, or runtime is needed.
            if (IsMusic) throw new InvalidDataException("This workflow is not a generic image checkpoint.");
            string[] names = ["noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w", "layers.0.w"];
            var tensors = names.Select((name, i) => (name, tensor: new { dtype = "BF16", shape = new[] { 1 }, data_offsets = new[] { i * 2, i * 2 + 2 } }))
                .ToDictionary(item => item.name, item => item.tensor);
            byte[] json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tensors);
            byte[] prefix = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(prefix, (ulong)json.Length);
            return Task.FromResult(HuggingFaceMediaDiscoveryProvider.ReadHeader(prefix, json, fileBytes));
        }
    }
}
