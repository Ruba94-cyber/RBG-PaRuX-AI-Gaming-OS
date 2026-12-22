using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Media discovery from Hugging Face: parsers, policy, lane evidence, refresh with a fake provider (no network), the merged
/// catalogue, best-proposed ranking, routing of installed discovered models, proposals and maintenance gating.</summary>
public sealed class MediaDiscoveryTests : IDisposable
{
    private const long Gib = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 10, 27, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-media-disc-" + Guid.NewGuid().ToString("N"));
    private static string Rev(char c) => new(c, 40);
    private static string Sha(char c) => new(c, 64);

    public MediaDiscoveryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // ---- publisher-shaped JSON (including explicit access fields returned by expand) ----

    private const string SearchJson = """
        [{"_id":"64bfcd5ff462a99a04fd1ec8","id":"stabilityai/stable-diffusion-xl-base-1.0","cardData":{"license":"openrail++","tags":["text-to-image"]},"gated":false,"lastModified":"2023-10-30T16:03:47.000Z","likes":8395,"private":false,"disabled":false,"sha":"462165984030d82259a11f4367a4eed129e94a7b","downloads":4282392,"tags":["diffusers","safetensors","text-to-image","license:openrail++"],"pipeline_tag":"text-to-image"},
         {"_id":"x","id":"someone/gated-thing","cardData":{"license":"other","license_name":"custom"},"gated":"manual","likes":3,"private":false,"disabled":false,"sha":"ac93e0dda1f6d448cae19bbfab8c5e720a5e48bc","downloads":9,"tags":["license:other"]},
         {"id":"../evil","downloads":1}]
        """;

    private const string TreeJson = """
        [{"type":"directory","oid":"3aa7","size":0,"path":"split_files"},
         {"type":"file","oid":"a634","size":1519,"path":".gitattributes"},
         {"type":"file","oid":"7b3f","size":12309866400,"lfs":{"oid":"2407613050b809ffdff18a4ac99af83ea6b95443ecebdf80e064a79c825574a6","size":12309866400,"pointerSize":136},"path":"split_files/diffusion_models/z_image_turbo_bf16.safetensors"},
         {"type":"file","oid":"1787","size":158826336,"lfs":{"oid":"NOT-HEX","size":158826336},"path":"split_files/loras/x.safetensors"}]
        """;

    [Fact]
    public void Search_parser_reads_live_shape_and_skips_unsafe_ids()
    {
        List<MediaRepoSummary> repos = HuggingFaceMediaDiscoveryProvider.ParseSearch(SearchJson);
        Assert.Equal(2, repos.Count);
        MediaRepoSummary sdxl = repos[0];
        Assert.Equal("openrail++", sdxl.License);
        Assert.Equal("false", sdxl.Gated);
        Assert.Equal(4282392, sdxl.Downloads);
        Assert.Equal(8395, sdxl.Likes);
        Assert.Equal(new DateTime(2023, 10, 30, 16, 3, 47, DateTimeKind.Utc), sdxl.LastModifiedUtc);
        Assert.Equal("462165984030d82259a11f4367a4eed129e94a7b", sdxl.Sha);
        Assert.Equal("manual", repos[1].Gated);
        Assert.Throws<MediaDiscoveryFetchException>(() => HuggingFaceMediaDiscoveryProvider.ParseSearch("{not json"));
    }

    [Theory]
    [InlineData("\"private\":false,\"gated\":false")]
    [InlineData("\"disabled\":false,\"gated\":false")]
    [InlineData("\"private\":false,\"disabled\":false")]
    [InlineData("\"private\":false,\"disabled\":false,\"gated\":\"false\"")]
    [InlineData("\"private\":\"false\",\"disabled\":false,\"gated\":false")]
    [InlineData("\"private\":false,\"disabled\":false,\"gated\":false,\"Private\":true")]
    public void SearchParserDoesNotTreatOmittedOrIllTypedAccessFlagsAsPublic(string fields)
    {
        string payload = "[{\"id\":\"synthetic/image\",\"cardData\":{\"license\":\"apache-2.0\"}," + fields + "}]";
        var row = Assert.Single(HuggingFaceMediaDiscoveryProvider.ParseSearch(payload));
        Assert.Equal(MediaDiscoveryPolicy.UnverifiedAccessFlags, MediaDiscoveryPolicy.RepoRefusal(row));
    }

    [Fact]
    public void SearchParserDiscardsAnAmbiguousPageInsteadOfChoosingTheLastAccessFlag()
    {
        const string payload = """
            [{"id":"synthetic/image","private":true,"private":false,"disabled":false,"gated":false}]
            """;
        Assert.Equal("bad_json", Assert.Throws<MediaDiscoveryFetchException>(
            () => HuggingFaceMediaDiscoveryProvider.ParseSearch(payload)).Code);
    }

    [Fact]
    public void Search_result_uses_pinned_server_url_preserves_lane_and_requires_sha_for_download()
    {
        MediaDiscoveredCandidate candidate = Cand("owner/repo", "checkpoint.safetensors", 42, lane: "uncensored", rev: 'a');
        candidate.Sha256 = Sha('b');

        MediaDiscoverySearchCandidateDto dto = MediaDiscoveryEndpoints.SearchDto(candidate);

        Assert.Equal("uncensored", dto.Lane);
        Assert.Equal("https://huggingface.co/owner/repo/resolve/" + Rev('a') + "/split/checkpoint.safetensors", dto.DownloadUrl);
        Assert.True(dto.Downloadable);

        candidate.Sha256 = null;
        dto = MediaDiscoveryEndpoints.SearchDto(candidate);
        Assert.False(dto.Downloadable);
        Assert.Null(dto.Sha256);

        candidate.Sha256 = "sha256:not-a-valid-hash";
        dto = MediaDiscoveryEndpoints.SearchDto(candidate);
        Assert.False(dto.Downloadable);
        Assert.Null(dto.Sha256);
    }

    [Theory]
    [InlineData("wan2.2-ti2v-5b", "video.generate", "safe_bf16.safetensors", true)]
    [InlineData("ltx-video", "video.generate", "safe_bf16.safetensors", true)]
    [InlineData("wan2.2-14b", "video.generate", "safe_bf16.safetensors", null)]
    [InlineData("WAN2.2-TI2V-5B", "video.generate", "wan2.2-ti2v-5b.safetensors", null)]
    [InlineData("unknown", "video.generate", "wan2.2-ti2v-5b.safetensors", null)]
    [InlineData("ltx-video", "video.generate", "blocked_mlx_bf16.safetensors", null)]
    [InlineData("ltx-video", "image.generate", "safe_bf16.safetensors", null)]
    public void Discovery_search_reports_only_supported_single_file_video_graph_inputs(
        string registryFamily, string capability, string fileName, bool? expected)
    {
        var candidate = Cand("owner/repo", fileName, 42, capability: capability, family: registryFamily);
        Assert.Equal(expected, MediaDiscoveryEndpoints.SearchDto(candidate).BundledVideoGraphAcceptsStartImage);
    }

    [Theory]
    [InlineData("wan2.2-ti2v-5b", "safe_bf16.safetensors", true)]
    [InlineData("ltx-video", "safe_bf16.safetensors", true)]
    [InlineData("ltx-video", "blocked_mlx_bf16.safetensors", null)]
    public void Merged_discovery_cards_use_the_registry_mapping_not_the_generated_catalogue_id(
        string registryFamily, string fileName, bool? expected)
    {
        var candidate = Cand("owner/repo", fileName, 42, capability: "video.generate", family: registryFamily);
        var merged = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped,
            new MediaDiscoveryCatalog { Candidates = { candidate } }, MediaCompanionRegistry.Shipped);
        var card = Assert.Single(View(merged, Hw()).Capabilities.Single(c => c.CapabilityId == "video.generate").Entries,
            e => e.Discovered);
        Assert.StartsWith("hf-", card.FamilyId);
        Assert.Equal(expected, card.BundledVideoGraphAcceptsStartImage);
    }

    [Fact]
    public void Resolver_only_search_result_can_download_with_consent_but_cannot_install_automatically()
    {
        Assert.False(MediaCatalogueActionPolicy.CanInstallAutomatically("resolver_only", downloadable: true));
        Assert.True(MediaCatalogueActionPolicy.CanInstallAutomatically("supported", downloadable: true));
        Assert.False(MediaCatalogueActionPolicy.CanInstallAutomatically("supported", downloadable: false));
    }

    [Fact]
    public void Tree_parser_keeps_files_and_only_valid_lfs_sha()
    {
        List<MediaRepoFile> files = HuggingFaceMediaDiscoveryProvider.ParseTree(TreeJson);
        Assert.Equal(3, files.Count);
        MediaRepoFile big = files.Single(f => f.Path.EndsWith("bf16.safetensors"));
        Assert.Equal(12309866400, big.SizeBytes);
        Assert.Equal("2407613050b809ffdff18a4ac99af83ea6b95443ecebdf80e064a79c825574a6", big.Sha256);
        Assert.Null(files.Single(f => f.Path == ".gitattributes").Sha256);
        Assert.Null(files.Single(f => f.Path == "split_files/loras/x.safetensors").Sha256);
    }

    // ---- policy ----

    [Theory]
    [InlineData("apache-2.0", null, null)]
    [InlineData("openrail++", null, null)]
    [InlineData("creativeml-openrail-m", null, null)]
    [InlineData(null, null, "unknown_license")]
    [InlineData("", null, "unknown_license")]
    [InlineData("other", null, "unknown_license")]
    [InlineData("other", "flux-1-dev-non-commercial-license", null)]
    [InlineData("other", "research-only-no-redistribution", "non_redistributable_license")]
    [InlineData("unknown", null, "non_redistributable_license")]
    public void License_policy(string? license, string? name, string? expected) =>
        Assert.Equal(expected, MediaDiscoveryPolicy.LicenseRefusal(license, name));

    [Fact]
    public void Gated_private_and_disabled_repositories_are_refused()
    {
        Assert.Equal("gated", MediaDiscoveryPolicy.RepoRefusal(new MediaRepoSummary { Gated = "auto", License = "mit" }));
        Assert.Equal("gated", MediaDiscoveryPolicy.RepoRefusal(new MediaRepoSummary { Gated = "true", License = "mit" }));
        Assert.Equal("private", MediaDiscoveryPolicy.RepoRefusal(new MediaRepoSummary { Private = true, License = "mit" }));
        Assert.Equal("disabled", MediaDiscoveryPolicy.RepoRefusal(new MediaRepoSummary { Disabled = true, License = "mit" }));
        Assert.Null(MediaDiscoveryPolicy.RepoRefusal(new MediaRepoSummary { License = "mit" }));
    }

    [Theory]
    [InlineData("model.safetensors", true)]
    [InlineData("diffusion_pytorch_model.fp16.safetensors", true)]
    [InlineData("unet.safetensors", true)]
    [InlineData("z_image_turbo_bf16.safetensors", false)]
    [InlineData("Qwen-Image-2.1-fp8.safetensors", false)]
    public void Generic_file_names_are_not_offered(string name, bool generic) =>
        Assert.Equal(generic, MediaDiscoveryPolicy.IsGenericFileName(name));

    [Fact]
    public void File_selection_skips_fragments_oversize_and_generic_names()
    {
        var files = new[]
        {
            new MediaRepoFile("vae/ae.safetensors", 300L * 1024 * 1024 / 2, null),
            new MediaRepoFile("model.safetensors", 6 * Gib, null),
            new MediaRepoFile("huge.safetensors", 60 * Gib, null),
            new MediaRepoFile("good-bf16.safetensors", 10 * Gib, null),
            new MediaRepoFile("good-fp8.safetensors", 5 * Gib, null)
        };
        var picked = MediaDiscoveryPolicy.SelectCheckpointFiles(files, out string? reason);
        Assert.Null(reason);
        Assert.Equal(new[] { "good-bf16.safetensors", "good-fp8.safetensors" }, picked.Select(f => f.Path));
        MediaDiscoveryPolicy.SelectCheckpointFiles(new[] { new MediaRepoFile("huge.safetensors", 60 * Gib, null) }, out string? r2);
        Assert.Equal("file_too_large", r2);
    }

    [Fact]
    public void Sharded_checkpoints_are_not_offered_because_a_single_shard_cannot_run()
    {
        var shards = new[]
        {
            new MediaRepoFile("transformer/diffusion_pytorch_model-00001-of-00009.safetensors", 5 * Gib, null),
            new MediaRepoFile("transformer/diffusion_pytorch_model-00002-of-00009.safetensors", 5 * Gib, null)
        };
        Assert.Empty(MediaDiscoveryPolicy.SelectCheckpointFiles(shards, out string? reason));
        Assert.Equal("sharded_checkpoint", reason);
        var mixed = shards.Append(new MediaRepoFile("qwen_image_fp8.safetensors", 20 * Gib, null));
        Assert.Equal("qwen_image_fp8.safetensors", Assert.Single(MediaDiscoveryPolicy.SelectCheckpointFiles(mixed, out _)).Path);
    }

    [Fact]
    public void Capability_follows_the_pipeline_tag_and_what_the_family_runs()
    {
        RegistryFamily z = MediaCompanionRegistry.Shipped.Families.First(f => f.Id == "z-image");
        Assert.Equal("image.generate", MediaDiscoveryPolicy.ResolveCapability(z, "text-to-image"));
        Assert.Null(MediaDiscoveryPolicy.ResolveCapability(z, "image-to-image")); // z-image has no edit pipeline
        Assert.Null(MediaDiscoveryPolicy.ResolveCapability(z, "text-to-video"));
        Assert.Null(MediaDiscoveryPolicy.ResolveCapability(z, "feature-extraction"));
    }

    // ---- lane evidence ----

    [Fact]
    public void Lane_needs_explicit_affirmative_evidence_and_stores_it()
    {
        var (lane, ev) = MediaLaneClassifier.Classify(new[] { "diffusers", "uncensored" }, null, "o/n");
        Assert.Equal("uncensored", lane);
        Assert.Contains("uncensored", ev);

        (lane, ev) = MediaLaneClassifier.Classify(Array.Empty<string>(), null, "abenzerps/Qwen-Image-2.1-Uncensored-Quantized");
        Assert.Equal("uncensored", lane);
        Assert.Contains("uncensored", ev);

        (lane, ev) = MediaLaneClassifier.Classify(Array.Empty<string>(), "# Model\nThis fine-tune ships with no safety filter and was trained on NSFW art.", "o/n");
        Assert.Equal("uncensored", lane);
        Assert.Contains("no safety filter", ev);

        (lane, ev) = MediaLaneClassifier.Classify(Array.Empty<string>(), "A general model.", "o/n");
        Assert.Equal(("standard", (string?)null), (lane, ev));
    }

    [Theory]
    [InlineData("This model does not generate NSFW content.")]
    [InlineData("NSFW content is filtered by the safety checker.")]
    [InlineData("We never ship NSFW outputs. Safe for work.")]
    [InlineData("Output is SFW only; no nsfw.")]
    public void Negated_mentions_are_not_evidence(string card) =>
        Assert.Equal("standard", MediaLaneClassifier.Classify(Array.Empty<string>(), card, "o/n").Lane);

    // ---- fake provider ----

    private static byte[] HeaderBytes(IEnumerable<string> tensorNames, string dtype = "BF16")
    {
        var sb = new StringBuilder("{");
        long off = 0;
        bool first = true;
        foreach (string n in tensorNames)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append($"\"{n}\":{{\"dtype\":\"{dtype}\",\"shape\":[4,8],\"data_offsets\":[{off},{off + 64}]}}");
            off += 64;
        }
        sb.Append('}');
        byte[] json = Encoding.UTF8.GetBytes(sb.ToString());
        return json;
    }

    private static readonly string[] ZImageTensors =
        { "noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w", "layers.0.w" };
    private static readonly string[] UnknownTensors = { "mystery.a", "mystery.b" };

    private sealed class FakeProvider : IMediaDiscoveryProvider
    {
        public Dictionary<string, List<MediaRepoSummary>> SearchByTag = new();
        public Dictionary<(string Tag, string Sort), List<MediaRepoSummary>> SearchOverrides = new();
        public Dictionary<string, List<MediaRepoFile>> Trees = new();
        public Dictionary<string, string[]> HeaderTensors = new();
        public Dictionary<string, SafetensorsHeader> Headers = new();
        public Dictionary<string, string?> Cards = new();
        public string? ETag = "W/\"abc\"";
        public Exception? SearchFailure;
        public bool ReturnUnsolicitedNotModified;
        public Func<CancellationToken, Task>? BeforeSearch;
        public List<MediaRepoSummary>? SearchByText;
        public Func<string, CancellationToken, Task>? BeforeTree;
        public int SearchCalls, TreeCalls, HeaderCalls, CardCalls, NotModifiedServed;
        public List<string> TreeRepos = new();
        public int MaxConcurrentTrees;
        private int _activeTrees;

        public async Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
        {
            Interlocked.Increment(ref SearchCalls);
            if (BeforeSearch is not null) await BeforeSearch(ct);
            if (SearchFailure is not null) throw SearchFailure;
            if (ReturnUnsolicitedNotModified) return new MediaSearchPage(true, ETag, []);
            if (!string.IsNullOrEmpty(query.Search) && SearchByText is not null) return new MediaSearchPage(false, null, SearchByText);
            if (knownETag is not null && knownETag == ETag) { NotModifiedServed++; return new MediaSearchPage(true, knownETag, Array.Empty<MediaRepoSummary>()); }
            if (SearchOverrides.TryGetValue((query.PipelineTag, query.Sort), out var overridden))
                return new MediaSearchPage(false, ETag, overridden);
            List<MediaRepoSummary> repos = query.Sort == "downloads" && query.Filters.Length == 1 && SearchByTag.TryGetValue(query.PipelineTag, out var l) ? l : new();
            return new MediaSearchPage(false, ETag, repos);
        }

        public async Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
        {
            Interlocked.Increment(ref TreeCalls);
            lock (TreeRepos) TreeRepos.Add(repoId);
            int active = Interlocked.Increment(ref _activeTrees);
            lock (TreeRepos) MaxConcurrentTrees = Math.Max(MaxConcurrentTrees, active);
            try
            {
                if (BeforeTree is not null) await BeforeTree(repoId, ct);
                return Trees.GetValueOrDefault(repoId) ?? new List<MediaRepoFile>();
            }
            finally { Interlocked.Decrement(ref _activeTrees); }
        }

        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct)
        { Interlocked.Increment(ref CardCalls); return Task.FromResult(Cards.GetValueOrDefault(repoId)); }

        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path, long fileBytes, CancellationToken ct)
        {
            Interlocked.Increment(ref HeaderCalls);
            if (Headers.TryGetValue(repoId + ":" + path, out SafetensorsHeader? header)
                || Headers.TryGetValue(repoId, out header)) return Task.FromResult(header);
            string[] names = HeaderTensors.GetValueOrDefault(repoId + ":" + path) ?? HeaderTensors.GetValueOrDefault(repoId) ?? UnknownTensors;
            byte[] json = HeaderBytes(names);
            byte[] prefix = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(prefix, (ulong)json.Length);
            return Task.FromResult(HuggingFaceMediaDiscoveryProvider.ReadHeader(prefix, json, fileBytes));
        }
    }

    private static MediaRepoSummary Repo(string id, long downloads, string license = "apache-2.0", string gated = "false", char sha = 'a',
        long likes = 10, params string[] tags) => new()
    {
        Id = id, Sha = Rev(sha), Downloads = downloads, Likes = likes, License = license, Gated = gated,
        LastModifiedUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), PipelineTag = "text-to-image", Tags = tags.ToList()
    };

    private static List<MediaRepoFile> OneFile(string name, long size = 10 * Gib, char sha = 'b') =>
        new() { new MediaRepoFile("split_files/diffusion_models/" + name, size, Sha(sha)) };

    private (MediaDiscoveryService Svc, FakeProvider Fake, MediaDiscoveryStore Store, Func<DateTime> Clock, Action<TimeSpan> Advance) Make(bool gaming = false)
    {
        DateTime t = Now;
        var fake = new FakeProvider();
        var store = new MediaDiscoveryStore(_dir);
        var svc = new MediaDiscoveryService(fake, store, MediaCompanionRegistry.Shipped, () => t, () => gaming, (_, _) => Task.CompletedTask);
        return (svc, fake, store, () => t, d => t += d);
    }

    [Fact]
    public async Task Refresh_persists_only_reviewed_music_metadata_and_never_requests_checkpoint_content()
    {
        var (svc, fake, store, clock, _) = Make();
        var official = Repo(MusicDiscoveryOffer.PublisherRepository, downloads: 10);
        official.PipelineTag = "text-to-audio";
        var unrelated = Repo("thirdparty/music", downloads: 1_000_000);
        unrelated.PipelineTag = "text-to-audio";
        fake.SearchByText = new List<MediaRepoSummary> { unrelated, official };
        fake.Trees[official.Id] = new List<MediaRepoFile>
        {
            new(MusicWorkflow.RepositoryPath, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256)
        };

        Assert.Equal("ok", (await svc.RefreshAsync(force: true, default)).Outcome);
        var candidate = Assert.Single(store.Load().Candidates);
        Assert.True(MusicDiscoveryOffer.IsEligible(candidate));
        Assert.Equal(clock(), candidate.LastSeenUtc);
        Assert.Equal(new[] { official.Id }, fake.TreeRepos);
        Assert.Equal(0, fake.HeaderCalls);
        Assert.Equal(0, fake.CardCalls);
        Assert.DoesNotContain(MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, store.Load(), MediaCompanionRegistry.Shipped)
            .Families, family => family.Id.StartsWith("hf-", StringComparison.Ordinal) && family.Capability == MusicDiscoveryOffer.Capability);
    }

    [Fact]
    public async Task Refresh_reviews_only_the_exact_cutout_publisher_file_without_reading_model_content()
    {
        var (svc, fake, store, clock, _) = Make();
        var official = Repo(CutoutModel.Repository, downloads: 10);
        official.PipelineTag = CutoutDiscoveryOffer.Pipeline;
        official.License = "mit";
        var unrelated = Repo("thirdparty/cutout", downloads: 1_000_000);
        unrelated.PipelineTag = CutoutDiscoveryOffer.Pipeline;
        fake.SearchByText = new List<MediaRepoSummary> { unrelated, official };
        fake.Trees[official.Id] = new List<MediaRepoFile>
        {
            new(CutoutModel.RepositoryPath, CutoutModel.Bytes, CutoutModel.Sha256)
        };

        Assert.Equal("ok", (await svc.RefreshAsync(force: true, default)).Outcome);
        MediaDiscoveryCatalog saved = store.Load();
        Assert.Empty(saved.Candidates); // Older builds still validate the safetensors list.
        var candidate = Assert.IsType<MediaDiscoveredCandidate>(saved.ReviewedCutout);
        Assert.True(CutoutDiscoveryOffer.IsEligible(candidate));
        Assert.Equal(clock(), candidate.LastSeenUtc);
        Assert.Equal(new[] { official.Id }, fake.TreeRepos);
        Assert.Equal(0, fake.HeaderCalls);
        Assert.Equal(0, fake.CardCalls);
        Assert.DoesNotContain(MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, store.Load(), MediaCompanionRegistry.Shipped)
            .Families, family => family.Id.StartsWith("hf-", StringComparison.Ordinal) && family.Capability == CutoutDiscoveryOffer.Capability);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Busy_refresh_preserves_exact_guided_publishers_and_refuses_missing_lfs_hash(bool exactMusicHash)
    {
        var (svc, fake, store, clock, _) = Make();
        var music = Repo(MusicDiscoveryOffer.PublisherRepository, downloads: 1, license: MusicWorkflow.License);
        music.PipelineTag = "text-to-audio";
        var cutout = Repo(CutoutModel.Repository, downloads: 1, license: CutoutModel.License);
        cutout.PipelineTag = CutoutDiscoveryOffer.Pipeline;
        foreach (string tag in new[] { "text-to-image", "image-to-image", "text-to-video" })
            fake.SearchOverrides[(tag, "downloads")] = Enumerable.Range(0, 20).Select(i =>
            {
                var repo = Repo("fixture/" + tag + "-" + i, downloads: 10000 - i);
                repo.PipelineTag = tag;
                return repo;
            }).ToList();

        fake.SearchByText = Enumerable.Range(0, 15).Select(i =>
        {
            var repo = Repo("fixture/audio-" + i, downloads: 20000 - i);
            repo.PipelineTag = "text-to-audio";
            return repo;
        }).Append(music).Append(cutout).ToList();
        fake.Trees[music.Id] =
            [new(MusicWorkflow.RepositoryPath, MusicWorkflow.CheckpointBytes,
                exactMusicHash ? MusicWorkflow.CheckpointSha256 : null)];
        fake.Trees[cutout.Id] = [new(CutoutModel.RepositoryPath, CutoutModel.Bytes, CutoutModel.Sha256)];

        Assert.Equal("ok", (await svc.RefreshAsync(force: true, default)).Outcome);
        MediaDiscoveryCatalog saved = store.Load();
        Assert.Equal(MediaDiscoveryService.MaxRepositoryInspections, fake.TreeRepos.Count);
        Assert.Contains(music.Id, fake.TreeRepos);
        Assert.Contains(cutout.Id, fake.TreeRepos);
        Assert.DoesNotContain(fake.TreeRepos, id => id.StartsWith("fixture/audio-", StringComparison.Ordinal));
        Assert.Equal(0, fake.HeaderCalls);
        Assert.Equal(0, fake.CardCalls);
        Assert.True(CutoutDiscoveryOffer.IsEligible(Assert.IsType<MediaDiscoveredCandidate>(saved.ReviewedCutout)));
        if (exactMusicHash)
        {
            var offer = Assert.Single(saved.Candidates);
            Assert.True(MusicDiscoveryOffer.IsEligible(offer));
            Assert.Equal(clock(), offer.LastSeenUtc);
        }
        else
            Assert.Empty(saved.Candidates);
    }

    [Fact]
    public async Task Live_search_requires_internet_master_and_switch_off_does_not_persist_or_block_retry()
    {
        var fake = new FakeProvider();
        var store = new MediaDiscoveryStore(_dir);
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet"));
        var svc = new MediaDiscoveryService(fake, store, MediaCompanionRegistry.Shipped, internetSettings: internet);

        MediaDiscoveryService.LiveSearchResult disabled = await svc.SearchLiveDetailedAsync("flux", default);
        Assert.Equal("internet_disabled", disabled.Status);
        Assert.Empty(disabled.Candidates);
        Assert.Equal(0, fake.SearchCalls);

        internet.SetEnabled(true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeSearch = async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        Task<MediaDiscoveryService.LiveSearchResult> inFlight = svc.SearchLiveDetailedAsync("flux", default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        internet.SetEnabled(false);
        MediaDiscoveryService.LiveSearchResult cancelled = await inFlight.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled_internet_off", cancelled.Status);
        Assert.Empty(store.Load().Candidates);
        Assert.Null(store.Load().LastAttemptUtc);
        Assert.Null(store.Load().LastErrorCode);

        internet.SetEnabled(true);
        fake.BeforeSearch = null;
        int callsBeforeRetry = fake.SearchCalls;
        Assert.Empty(await svc.SearchLiveAsync("flux", default));
        Assert.True(fake.SearchCalls > callsBeforeRetry);
        Assert.Empty(store.Load().Candidates);
        Assert.Null(store.Load().LastAttemptUtc);
    }

    private (MediaDiscoveryService Svc, FakeProvider Fake, MediaDiscoveryStore Store) MakeLive(TimeSpan budget, Func<DateTime>? utcNow = null)
    {
        var fake = new FakeProvider();
        var store = new MediaDiscoveryStore(_dir);
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet-live"));
        internet.SetEnabled(true);
        var svc = new MediaDiscoveryService(fake, store, MediaCompanionRegistry.Shipped, utcNow ?? (() => Now), () => false,
            (_, _) => Task.CompletedTask, internet, budget);
        return (svc, fake, store);
    }

    private static List<MediaRepoSummary> ManyZImageRepos(FakeProvider fake, int count, string relevantId)
    {
        var repos = new List<MediaRepoSummary>();
        for (int i = 0; i < count; i++)
        {
            string id = i == count - 1 ? relevantId : "noise/z-image-variant-" + i;
            repos.Add(Repo(id, downloads: 1_000_000 - i * 1000));
            fake.Trees[id] = OneFile("z_image_turbo_bf16.safetensors");
            fake.HeaderTensors[id] = ZImageTensors;
        }
        return repos;
    }

    [Fact]
    public async Task Refresh_persists_supported_safetensors_from_a_mixed_repository_before_the_file_budget()
    {
        var (svc, fake, store, _, _) = Make();
        const string repo = "synthetic/z-image-turbo";
        fake.SearchByTag["text-to-image"] = new() { Repo(repo, downloads: 100) };
        fake.Trees[repo] = Enumerable.Range(1, MediaDiscoveryPolicy.MaxFilesPerRepo + 1)
            .Select(i => new MediaRepoFile($"z_image_{i}_Q4_K_M.gguf", 12 * Gib, Sha('b'))).ToList();
        fake.Trees[repo].Add(new MediaRepoFile("z_image_bf16.safetensors", 6 * Gib, Sha('c')));
        fake.HeaderTensors[repo] = ZImageTensors;

        Assert.Equal("ok", (await svc.RefreshAsync(force: true, default)).Outcome);
        var candidate = Assert.Single(store.Load().Candidates);
        Assert.Equal("z_image_bf16.safetensors", candidate.Path);
        Assert.Equal("bf16", candidate.Precision);
        Assert.Equal(Sha('c'), candidate.Sha256);
        Assert.Equal(1, fake.HeaderCalls);
    }

    [Theory]
    [InlineData("z_image_Q4_K_M.gguf", "q4_k_m")]
    [InlineData("z_image_custom.gguf", "unknown")]
    public async Task Explicit_live_search_never_invents_gguf_quantization(string file, string expectedPrecision)
    {
        var (svc, fake, store) = MakeLive(TimeSpan.FromSeconds(30));
        const string repo = "synthetic/z-image-turbo";
        fake.SearchByText = new() { Repo(repo, downloads: 100) };
        fake.Trees[repo] = OneFile(file);

        var result = await svc.SearchLiveDetailedAsync("z image", default);
        Assert.Equal("ok", result.Status);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(expectedPrecision, candidate.Precision);
        Assert.Equal(0, fake.HeaderCalls);
        Assert.Empty(store.Load().Candidates);
    }

    [Fact]
    public async Task Live_search_keeps_mixed_results_without_losing_the_supported_catalogue_row()
    {
        var (svc, fake, store) = MakeLive(TimeSpan.FromSeconds(30));
        const string repo = "synthetic/z-image-turbo";
        fake.SearchByText = new() { Repo(repo, downloads: 100) };
        fake.Trees[repo] = new()
        {
            new("z_image_Q4_K_M.gguf", 9 * Gib, Sha('b')),
            new("z_image_bf16.safetensors", 6 * Gib, Sha('c'))
        };
        fake.HeaderTensors[repo] = ZImageTensors;

        var result = await svc.SearchLiveDetailedAsync("z image", default);
        Assert.Equal("ok", result.Status);
        Assert.Equal(2, result.Candidates.Count);
        Assert.Contains(result.Candidates, c => c.Path == "z_image_Q4_K_M.gguf");
        var persisted = Assert.Single(store.Load().Candidates);
        Assert.Equal("z_image_bf16.safetensors", persisted.Path);
        Assert.Equal(Sha('c'), persisted.Sha256);
        Assert.Equal(1, fake.HeaderCalls);
    }

    [Theory]
    [InlineData("license")]
    [InlineData("access")]
    [InlineData("revision")]
    [InlineData("lane")]
    [InlineData("pipeline")]
    public async Task Explicit_live_search_withholds_conflicting_publisher_rows_but_preserves_the_consistent_sibling(string conflict)
    {
        var (svc, fake, store) = MakeLive(TimeSpan.FromSeconds(30));
        const string rejected = "synthetic/z-image-turbo";
        const string kept = "synthetic/z-image-current";
        var first = Repo(rejected, downloads: 100);
        var second = Repo(rejected, downloads: 1000, license: conflict == "license" ? "proprietary" : "apache-2.0",
            gated: conflict == "access" ? "manual" : "false", sha: conflict == "revision" ? 'c' : 'a');
        if (conflict == "lane") second.Tags.Add("uncensored");
        if (conflict == "pipeline") second.PipelineTag = "image-to-image";
        fake.SearchByText = new() { first, second, Repo(kept, downloads: 2) };
        fake.Trees[rejected] = OneFile("z_image_turbo_bf16.safetensors");
        fake.Trees[kept] = OneFile("z_image_current_bf16.safetensors");
        fake.HeaderTensors[rejected] = ZImageTensors;
        fake.HeaderTensors[kept] = ZImageTensors;

        var result = await svc.SearchLiveDetailedAsync("z image", default);
        Assert.Equal("partial", result.Status);
        Assert.Contains("publisher metadata disagreed", result.Message, StringComparison.Ordinal);
        Assert.Equal(kept, Assert.Single(result.Candidates).RepoId);
        Assert.Equal(kept, Assert.Single(fake.TreeRepos));
        Assert.Equal(kept, Assert.Single(store.Load().Candidates).RepoId);
    }

    [Fact]
    public async Task Explicit_live_search_does_not_inspect_a_non_hex_revision_even_if_its_length_matches()
    {
        var (svc, fake, store) = MakeLive(TimeSpan.FromSeconds(30));
        const string repo = "synthetic/z-image";
        fake.SearchByText = new() { Repo(repo, downloads: 1, sha: 'g') };
        fake.Trees[repo] = OneFile("z_image_bf16.safetensors");
        fake.HeaderTensors[repo] = ZImageTensors;

        var result = await svc.SearchLiveDetailedAsync("z image", default);
        Assert.Empty(result.Candidates);
        Assert.Equal(0, fake.TreeCalls);
        Assert.Empty(store.Load().Candidates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_alternate_term_is_incomplete_and_an_immediate_retry_runs_again(bool hasCandidate)
    {
        var (svc, fake, _) = MakeLive(TimeSpan.FromSeconds(30));
        const string repo = "synthetic/z-image-turbo";
        fake.SearchByText = new() { Repo(repo, downloads: 100) };
        fake.Trees[repo] = hasCandidate ? OneFile("z_image_bf16.safetensors") : [];
        fake.HeaderTensors[repo] = ZImageTensors;
        fake.BeforeSearch = _ => fake.SearchCalls == 2
            ? Task.FromException(new MediaDiscoveryFetchException("rate_limited"))
            : Task.CompletedTask;

        var incomplete = await svc.SearchLiveDetailedAsync("z image turbo", default);
        Assert.Equal(hasCandidate ? "partial" : "search_incomplete", incomplete.Status);
        Assert.Contains("alternate search term could not be checked", incomplete.Message, StringComparison.Ordinal);
        Assert.Equal(hasCandidate ? 1 : 0, incomplete.Candidates.Count);
        Assert.Equal(2, fake.SearchCalls);

        var retry = await svc.SearchLiveDetailedAsync("z image turbo", default);
        Assert.Equal(hasCandidate ? "ok" : "empty", retry.Status);
        Assert.True(fake.SearchCalls > 2);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("revision")]
    [InlineData("digest")]
    [InlineData("length")]
    [InlineData("licence")]
    [InlineData("absent")]
    [InlineData("partial-absence")]
    [InlineData("same-clock-conflict")]
    [InlineData("same-clock-unrelated")]
    public async Task Keyword_search_preserves_only_an_exact_current_batch_offer(string change)
    {
        DateTime clock = Now;
        var (svc, fake, store) = MakeLive(TimeSpan.FromSeconds(30), () => clock);
        const string repo = "synthetic/z-image-turbo";
        fake.SearchByText = new() { Repo(repo, downloads: 100) };
        fake.Trees[repo] = OneFile("z_image_bf16.safetensors");
        fake.HeaderTensors[repo] = ZImageTensors;

        Assert.Equal("ok", (await svc.SearchLiveDetailedAsync("z image", default)).Status);
        MediaDiscoveryCatalog feed = store.Load();
        MediaDiscoveredCandidate original = Assert.Single(feed.Candidates);
        feed.LastSuccessUtc = Now;
        feed.AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion;
        store.Save(feed);

        clock = change.StartsWith("same-clock-", StringComparison.Ordinal) ? Now : Now.AddMinutes(1);
        string lookedUp = change == "same-clock-unrelated" ? "unrelated/z-image-turbo" : repo;
        fake.SearchByText = change == "absent" ? [] : [Repo(lookedUp, downloads: 150,
            sha: change is "revision" or "same-clock-conflict" ? 'c' : 'a',
            license: change == "licence" ? "mit" : "apache-2.0")];
        MediaRepoFile file = Assert.Single(fake.Trees[repo]);
        fake.HeaderTensors[lookedUp] = ZImageTensors;
        fake.Trees[lookedUp] = [file with
        {
            Sha256 = change == "digest" ? Sha('d') : file.Sha256,
            SizeBytes = file.SizeBytes + (change == "length" ? 1 : 0)
        }];

        if (change == "partial-absence")
        {
            int secondLookup = fake.SearchCalls + 2;
            fake.BeforeSearch = _ => fake.SearchCalls == secondLookup
                ? Task.FromException(new MediaDiscoveryFetchException("rate_limited")) : Task.CompletedTask;
            fake.Trees[lookedUp] = [];
        }

        var result = await svc.SearchLiveDetailedAsync("z image turbo", default);
        if (change is "absent" or "partial-absence") Assert.Empty(result.Candidates);
        else Assert.Equal(150, Assert.Single(result.Candidates).Downloads);
        MediaDiscoveryCatalog saved = store.Load();
        Assert.Equal(Now, saved.LastSuccessUtc);
        if (change == "same-clock-conflict")
        {
            Assert.Empty(saved.Candidates);
            return;
        }

        if (change == "partial-absence") Assert.Equal("search_incomplete", result.Status);
        bool keepsBatch = change is "same" or "absent" or "partial-absence" or "same-clock-unrelated";
        MediaDiscoveredCandidate row = Assert.Single(saved.Candidates);
        Assert.Equal(repo, row.RepoId);
        Assert.Equal(keepsBatch ? Now : clock, row.LastSeenUtc);
        Assert.Equal(keepsBatch ? original.Downloads : 150, row.Downloads);
        var catalogue = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, saved, MediaCompanionRegistry.Shipped);
        MediaCatalogueResponse view = MediaCatalogueView.Build(catalogue, Hw(), "test", "standard",
            new HashSet<string>(), _ => null, discoveredUsable: true, batchObservedUtc: saved.LastSuccessUtc);
        var visible = Assert.Single(view.Capabilities.SelectMany(capability => capability.Entries),
            candidate => candidate.Discovered);
        Assert.Equal(keepsBatch, visible.Downloadable);
    }

    [Fact]
    public async Task Live_search_inspects_a_bounded_relevant_subset_in_parallel_and_reuses_the_answer_for_the_other_lane()
    {
        var (svc, fake, _) = MakeLive(TimeSpan.FromSeconds(30));
        fake.SearchByText = ManyZImageRepos(fake, 40, "exact/zimage-turbo-special");
        fake.BeforeTree = (_, ct) => Task.Delay(50, ct);

        MediaDiscoveryService.LiveSearchResult first = await svc.SearchLiveDetailedAsync("zimage turbo special", default);

        Assert.Equal("ok", first.Status);
        Assert.Equal(MediaDiscoveryService.MaxLiveInspections, fake.TreeCalls);
        Assert.Contains("exact/zimage-turbo-special", fake.TreeRepos); // least downloaded, closest name: inspected
        Assert.InRange(fake.MaxConcurrentTrees, 2, MediaDiscoveryService.LiveInspectionParallelism);
        Assert.Contains("40 matched", first.Message, StringComparison.Ordinal);
        int searches = fake.SearchCalls, trees = fake.TreeCalls;

        MediaDiscoveryService.LiveSearchResult second = await svc.SearchLiveDetailedAsync("ZImage Turbo Special ", default);
        Assert.Same(first, second);
        Assert.Equal(searches, fake.SearchCalls);
        Assert.Equal(trees, fake.TreeCalls);
    }

    [Fact]
    public async Task Live_search_deadline_returns_verified_partial_results_marked_incomplete_not_empty()
    {
        var (svc, fake, store) = MakeLive(TimeSpan.FromMilliseconds(800));
        fake.SearchByText = ManyZImageRepos(fake, 6, "fast/z-image-quick");
        fake.BeforeTree = (repo, ct) => repo == "fast/z-image-quick" ? Task.CompletedTask : Task.Delay(Timeout.InfiniteTimeSpan, ct);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        MediaDiscoveryService.LiveSearchResult result = await svc.SearchLiveDetailedAsync("z-image quick", default).WaitAsync(TimeSpan.FromSeconds(10));
        sw.Stop();

        Assert.Equal("partial_timeout", result.Status);
        Assert.StartsWith("Search incomplete", result.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "fast/z-image-quick" }, result.Candidates.Select(c => c.RepoId).Distinct().ToArray());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "deadline must bound the search: " + sw.Elapsed);
        Assert.Contains(store.Load().Candidates, c => c.RepoId == "fast/z-image-quick");

        // An incomplete answer is never reused: the next search runs again.
        int searches = fake.SearchCalls;
        await svc.SearchLiveDetailedAsync("z-image quick", default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fake.SearchCalls > searches);
    }

    [Fact]
    public async Task Live_search_deadline_with_nothing_verified_reports_search_timeout()
    {
        var (svc, fake, store) = MakeLive(TimeSpan.FromMilliseconds(500));
        fake.SearchByText = ManyZImageRepos(fake, 3, "slow/z-image");
        fake.BeforeTree = (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);

        MediaDiscoveryService.LiveSearchResult result = await svc.SearchLiveDetailedAsync("z-image", default).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("search_timeout", result.Status);
        Assert.Contains("not a \"no results\" answer", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.Candidates);
        Assert.Empty(store.Load().Candidates);
    }

    [Fact]
    public async Task Live_search_hanging_search_request_times_out_and_caller_cancellation_still_propagates()
    {
        var (svc, fake, _) = MakeLive(TimeSpan.FromMilliseconds(400));
        fake.BeforeSearch = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        MediaDiscoveryService.LiveSearchResult timedOut = await svc.SearchLiveDetailedAsync("qwen-image 2.1", default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("search_timeout", timedOut.Status);

        var (svc2, fake2, _) = MakeLive(TimeSpan.FromSeconds(30));
        fake2.BeforeSearch = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc2.SearchLiveDetailedAsync("qwen-image 2.1", cts.Token));
    }

    [Fact]
    public async Task Live_search_unreadable_repositories_are_reported_as_incomplete()
    {
        var (svc, fake, _) = MakeLive(TimeSpan.FromSeconds(30));
        fake.SearchByText = ManyZImageRepos(fake, 3, "broken/z-image");
        fake.BeforeTree = (_, _) => throw new MediaDiscoveryFetchException("server_error");

        MediaDiscoveryService.LiveSearchResult result = await svc.SearchLiveDetailedAsync("z-image", default);

        Assert.Equal("search_incomplete", result.Status);
        Assert.Contains("3 repositories could not be read", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Live_search_failure_of_the_search_request_is_not_an_empty_answer()
    {
        var (svc, fake, _) = MakeLive(TimeSpan.FromSeconds(30));
        fake.SearchFailure = new MediaDiscoveryFetchException("rate_limited");
        MediaDiscoveryService.LiveSearchResult result = await svc.SearchLiveDetailedAsync("flux", default);
        Assert.Equal("search_failed", result.Status);
        Assert.Contains("rate_limited", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Live_search_rejects_blank_queries_before_touching_hugging_face()
    {
        var (svc, fake, _, _, _) = Make();
        Assert.Empty(await svc.SearchLiveAsync(" ", default));
        Assert.Equal(0, fake.SearchCalls);
    }

    [Fact]
    public void Live_media_search_remains_desktop_only_for_paired_sessions()
    {
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", "/api/v1/media/discovery/search"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", "/api/v1/media/discovery/search?query=flux"));
    }

    [Fact]
    public async Task Manual_refresh_switch_off_does_not_persist_failure_or_cooldown_and_can_retry()
    {
        var fake = new FakeProvider();
        var store = new MediaDiscoveryStore(_dir);
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet"));
        internet.SetEnabled(true);
        var svc = new MediaDiscoveryService(fake, store, MediaCompanionRegistry.Shipped, internetSettings: internet);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeSearch = async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };

        Task<MediaDiscoveryRefreshResultDto> inFlight = svc.RefreshAsync(false, default, internet.SwitchOffToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        internet.SetEnabled(false);
        MediaDiscoveryRefreshResultDto cancelled = await inFlight.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled_internet_off", cancelled.Outcome);
        Assert.Null(store.Load().LastAttemptUtc);
        Assert.Null(store.Load().LastSuccessUtc);
        Assert.Null(store.Load().LastErrorCode);
        Assert.Null(store.Load().NextRefreshUtc);
        Assert.Empty(store.Load().Candidates);

        internet.SetEnabled(true);
        fake.BeforeSearch = null;
        int callsBeforeRetry = fake.SearchCalls;
        MediaDiscoveryRefreshResultDto retried = await svc.RefreshAsync(false, default, internet.SwitchOffToken);
        Assert.Equal("ok", retried.Outcome);
        Assert.True(fake.SearchCalls > callsBeforeRetry);
        Assert.NotNull(store.Load().LastAttemptUtc);
    }

    private static FakeProvider Seed(FakeProvider f)
    {
        f.SearchByTag["text-to-image"] = new()
        {
            Repo("good/z-image-fine", 50_000, "apache-2.0", sha: 'a', likes: 100),
            Repo("gate/z-image-gated", 90_000, "apache-2.0", "manual", 'c'),
            Repo("nolic/z-image-nolic", 80_000, "", sha: 'd'),
            Repo("wild/Z-Image-Uncensored", 20_000, "mit", sha: 'e'),
            Repo("odd/mystery-model", 70_000, "mit", sha: 'f'),
            Repo("generic/named-model", 60_000, "mit", sha: '1')
        };
        f.Trees["good/z-image-fine"] = OneFile("z_fine_bf16.safetensors");
        f.Trees["wild/Z-Image-Uncensored"] = OneFile("z_wild_fp8.safetensors", 6 * Gib, 'c');
        f.Trees["odd/mystery-model"] = OneFile("mystery_bf16.safetensors");
        f.Trees["generic/named-model"] = new() { new MediaRepoFile("model.safetensors", 10 * Gib, Sha('d')) };
        f.HeaderTensors["good/z-image-fine"] = ZImageTensors;
        f.HeaderTensors["wild/Z-Image-Uncensored"] = ZImageTensors;
        f.Cards["good/z-image-fine"] = "A fine general model.";
        return f;
    }

    [Fact]
    public async Task Refresh_keeps_only_runnable_ungated_licensed_repositories_and_records_why_others_were_refused()
    {
        var (svc, fake, store, _, _) = Make();
        Seed(fake);
        MediaDiscoveryRefreshResultDto r = await svc.RefreshAsync(false, default);

        Assert.Equal("ok", r.Outcome);
        MediaDiscoveryCatalog cat = store.Load();
        Assert.Equal(2, cat.Candidates.Count);
        MediaDiscoveredCandidate fine = cat.Candidates.Single(c => c.RepoId == "good/z-image-fine");
        Assert.Equal("image.generate", fine.Capability);
        Assert.Equal("z-image", fine.RegistryFamilyId);
        Assert.Equal("standard", fine.Lane);
        Assert.Equal(Rev('a'), fine.Revision);
        Assert.Equal(Sha('b'), fine.Sha256);
        Assert.Equal(10 * Gib, fine.SizeBytes);
        Assert.Equal("bf16", fine.Precision);
        Assert.Equal(50_000, fine.Downloads);
        MediaDiscoveredCandidate wild = cat.Candidates.Single(c => c.RepoId == "wild/Z-Image-Uncensored");
        Assert.Equal("uncensored", wild.Lane);
        Assert.Contains("uncensored", wild.LaneEvidence);

        // Gated and unlicensed repositories never reached the tree/header calls.
        Assert.DoesNotContain("gate/z-image-gated", fake.TreeRepos);
        Assert.DoesNotContain("nolic/z-image-nolic", fake.TreeRepos);
        string Outcome(string id) => cat.Inspected.Single(i => i.RepoId == id).Outcome;
        Assert.Equal("rejected:gated", Outcome("gate/z-image-gated"));
        Assert.Equal("rejected:unknown_license", Outcome("nolic/z-image-nolic"));
        Assert.Equal("rejected:family_unidentified", Outcome("odd/mystery-model"));
        Assert.Equal("rejected:generic_or_unsafe_file_name", Outcome("generic/named-model"));
        Assert.Equal("accepted", Outcome("good/z-image-fine"));
        Assert.NotNull(cat.LastSuccessUtc);
        Assert.True(cat.NextRefreshUtc > Now);
    }

    [Fact]
    public async Task Popular_image_repositories_do_not_starve_live_video_discovery()
    {
        var (svc, fake, store, _, _) = Make();
        List<MediaRepoSummary> images = Enumerable.Range(0, 40)
            .Select(i => Repo($"image/model-{i:00}", 1_000_000 - i, sha: (char)('a' + i % 20)))
            .ToList();
        fake.SearchByTag["text-to-image"] = images;

        MediaRepoSummary video = Repo("video/ltx-video", 1, sha: '9');
        video.PipelineTag = "text-to-video";
        fake.SearchByTag["text-to-video"] = new() { video };
        fake.Trees[video.Id] = OneFile("ltx-video-2b.safetensors");
        fake.Headers[video.Id] = new SafetensorsHeader(1, 1, new[]
        {
            new SafetensorsTensor("model.diffusion_model.transformer_blocks.0.weight", "BF16", new long[] { 4, 8 }, 0, 64),
            new SafetensorsTensor("model.diffusion_model.patchify_proj.weight", "BF16", new long[] { 2048, 128 }, 64, 128),
            new SafetensorsTensor("model.diffusion_model.caption_projection.weight", "BF16", new long[] { 4, 8 }, 128, 192),
            new SafetensorsTensor("vae.decoder.weight", "BF16", new long[] { 4, 8 }, 192, 256)
        }, new Dictionary<string, string>());

        MediaDiscoveryRefreshResultDto result = await svc.RefreshAsync(true, default);

        Assert.Equal("ok", result.Outcome);
        Assert.Contains(video.Id, fake.TreeRepos);
        MediaDiscoveredCandidate discovered = Assert.Single(store.Load().Candidates, c => c.RepoId == video.Id);
        Assert.Equal("video.generate", discovered.Capability);
        Assert.Equal("ltx-video", discovered.RegistryFamilyId);
    }

    [Fact]
    public async Task Unchanged_repositories_are_not_inspected_again_and_searches_use_the_etag()
    {
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        await svc.RefreshAsync(false, default);
        int trees = fake.TreeCalls, headers = fake.HeaderCalls;
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));
        MediaDiscoveryRefreshResultDto r = await svc.RefreshAsync(false, default);
        Assert.Equal("ok", r.Outcome);
        Assert.Equal(trees, fake.TreeCalls);
        Assert.Equal(headers, fake.HeaderCalls);
        Assert.True(fake.NotModifiedServed > 0);
        Assert.Equal(2, store.Load().Candidates.Count);
    }

    [Fact]
    public async Task RefreshDoesNotSendOldEtagsWhoseAccessFlagsWereNotProven()
    {
        var (svc, fake, store, _, _) = Make();
        Seed(fake);
        var query = new MediaSearchQuery("text-to-image", "downloads", ["safetensors"], 1);
        store.Save(new MediaDiscoveryCatalog
        {
            SearchCache =
            [
                new MediaSearchCacheEntry
                {
                    Key = query.CacheKey, ETag = fake.ETag, FetchedUtc = Now,
                    Repos = [Repo("legacy/unchecked-image", 99_999, "apache-2.0")]
                }
            ]
        });
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.Equal(0, fake.NotModifiedServed);
        MediaDiscoveryCatalog refreshed = store.Load();
        Assert.DoesNotContain(refreshed.SearchCache, row => row.Key == query.CacheKey);
        Assert.Contains(refreshed.Candidates, candidate => candidate.RepoId == "good/z-image-fine");
        Assert.DoesNotContain(refreshed.Candidates, candidate => candidate.RepoId == "legacy/unchecked-image");
    }

    [Fact]
    public async Task Unsolicited304DoesNotCreateAnEmptySuccessfulCatalogue()
    {
        var (svc, fake, store, _, _) = Make();
        fake.ReturnUnsolicitedNotModified = true;
        MediaDiscoveryRefreshResultDto result = await svc.RefreshAsync(false, default);
        Assert.Equal("unverified_search_not_modified", result.ErrorCode);
        Assert.Null(store.Load().LastSuccessUtc);
        Assert.Empty(store.Load().Candidates);
    }

    [Fact]
    public async Task LegacyUnprovenCatalogueRemainsVisibleButCannotRecommendTransfersUntilRefreshed()
    {
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        MediaDiscoveryCatalog legacy = store.Load();
        Assert.Equal(MediaDiscoveryCatalog.CurrentAccessProofVersion, legacy.AccessProofVersion);
        legacy.AccessProofVersion = 0;
        legacy.SearchCache.Clear();
        store.Save(legacy);

        MediaDiscoveryLive.DirectoryOverride = _dir;
        try
        {
            var read = MediaDiscoveryLive.ReadSnapshot();
            Assert.Equal(legacy.LastSuccessUtc, read.Status.LastSuccess);
            Assert.Equal("access_proof_refresh_required", read.Status.Error);
            Assert.False(MediaDiscoveryLive.IsDiscoveryUsable(read.Status, Now, () => true));
            Assert.Contains(read.Catalogue.Families.SelectMany(family => family.Variants),
                variant => variant.IsDiscovered);
            var view = MediaCatalogueView.Build(read.Catalogue, Hw(), "test", "standard",
                new HashSet<string>(), _ => null, discoveredUsable: MediaDiscoveryLive.IsDiscoveryUsable(read.Status, Now, () => true),
                batchObservedUtc: read.Status.LastSuccess);
            Assert.All(view.Capabilities.SelectMany(capability => capability.Entries).Where(entry => entry.Discovered),
                entry => Assert.False(entry.Downloadable || entry.IsBestProposed));
        }
        finally { MediaDiscoveryLive.DirectoryOverride = null; }

        fake.ETag = "W/\"fresh-access-proof\"";
        advance(TimeSpan.FromMinutes(10));
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.True(store.Load().HasCurrentAccessProof);
        MediaDiscoveryLive.DirectoryOverride = _dir;
        try { Assert.Null(MediaDiscoveryLive.ReadSnapshot().Status.Error); }
        finally { MediaDiscoveryLive.DirectoryOverride = null; }
    }

    [Fact]
    public async Task FutureProofVersionIsNotOverwrittenByAnOlderRuntime()
    {
        var (svc, fake, store, _, _) = Make();
        store.Save(new MediaDiscoveryCatalog
        {
            AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion + 1,
            LastSuccessUtc = Now
        });
        string exact = File.ReadAllText(store.FilePath);
        MediaDiscoveryRefreshResultDto result = await svc.RefreshAsync(true, default);
        Assert.Equal("newer_access_proof", result.ErrorCode);
        Assert.Equal(0, fake.SearchCalls);
        Assert.Equal(exact, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public async Task A_new_commit_is_inspected_again_and_replaces_the_pinned_revision()
    {
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        await svc.RefreshAsync(false, default);
        fake.ETag = "W/\"changed\"";
        fake.SearchByTag["text-to-image"][0].Sha = Rev('9');
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));
        await svc.RefreshAsync(false, default);
        Assert.Equal(Rev('9'), store.Load().Candidates.Single(c => c.RepoId == "good/z-image-fine").Revision);
    }

    [Theory]
    [InlineData("gated-observation")]
    [InlineData("different-revision")]
    [InlineData("different-license")]
    [InlineData("different-lane")]
    [InlineData("unverified-revision")]
    [InlineData("explicit-refusal")]
    public async Task NewConflictingOrRefusedRepositoryEvidenceRetiresItsOldOffersAndRequiresReinspection(string change)
    {
        const string repository = "good/z-image-fine";
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.Contains(store.Load().Candidates, candidate => candidate.RepoId == repository);

        fake.ETag = "W/\"observations-changed\"";
        var original = fake.SearchByTag["text-to-image"][0];
        if (change == "explicit-refusal") original.Disabled = true;
        else if (change == "unverified-revision") original.Sha = null;
        else
        {
            var other = Repo(repository, 1, change == "different-license" ? "mit" : "apache-2.0",
                change == "gated-observation" ? "manual" : "false", change == "different-revision" ? '9' : 'a');
            other.PipelineTag = original.PipelineTag;
            if (change == "different-lane") other.Tags.Add("uncensored");
            fake.SearchOverrides[("text-to-image", "trendingScore")] = [other];
        }
        fake.TreeRepos.Clear();
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);

        MediaDiscoveryCatalog filtered = store.Load();
        Assert.DoesNotContain(filtered.Candidates, candidate => candidate.RepoId == repository);
        Assert.Contains(filtered.Candidates, candidate => candidate.RepoId == "wild/Z-Image-Uncensored");
        Assert.DoesNotContain(repository, fake.TreeRepos);
        var observation = Assert.Single(filtered.Inspected, row => row.RepoId == repository);
        Assert.Equal(change switch
        {
            "explicit-refusal" => "rejected:disabled",
            "unverified-revision" => "rejected:unverified_repository_revision",
            _ => "rejected:conflicting_repository_metadata"
        }, observation.Outcome);
        Assert.Empty(observation.Revision);

        fake.SearchOverrides.Clear();
        original.Disabled = false;
        original.Sha = Rev('a');
        fake.ETag = "W/\"consistent-again\"";
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.Contains(repository, fake.TreeRepos);
        Assert.Contains(store.Load().Candidates, candidate => candidate.RepoId == repository && candidate.Revision == Rev('a'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStableRevisionDoesNotRenewAnOldLicenseOrDefaultLane(bool laneOnly)
    {
        const string repository = "good/z-image-fine";
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        var before = Assert.Single(store.Load().Candidates, candidate => candidate.RepoId == repository);

        var changed = fake.SearchByTag["text-to-image"][0];
        if (laneOnly) changed.Tags.Add("uncensored");
        else
        {
            changed.License = "other";
            changed.LicenseName = "Custom Fixture Terms";
        }
        fake.ETag = "W/\"updated-admission\"";
        fake.TreeRepos.Clear();
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);

        MediaDiscoveryCatalog refreshed = store.Load();
        Assert.Contains(repository, fake.TreeRepos);
        var after = Assert.Single(refreshed.Candidates, candidate => candidate.RepoId == repository);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.Sha256, after.Sha256);
        Assert.Equal(laneOnly ? "uncensored" : "standard", after.Lane);
        Assert.Equal(laneOnly ? before.License : "other (Custom Fixture Terms)", after.License);
    }

    [Fact]
    public async Task ChangedAdmissionWithdrawsAnExistingOfferEvenBeyondTheInspectionBudget()
    {
        const string repository = "good/z-image-fine";
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.Contains(store.Load().Candidates, candidate => candidate.RepoId == repository);

        var changed = fake.SearchByTag["text-to-image"][0];
        changed.Tags.Add("uncensored");
        fake.SearchByTag["text-to-image"] = Enumerable.Range(0, MediaDiscoveryService.MaxRepositoryInspections)
            .Select(i => Repo($"noise/image-{i:00}", 1_000_000 - i))
            .Append(changed).ToList();
        fake.ETag = "W/\"updated-admission-bounded\"";
        fake.TreeRepos.Clear();
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));

        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.DoesNotContain(repository, fake.TreeRepos);
        Assert.DoesNotContain(store.Load().Candidates, candidate => candidate.RepoId == repository);
    }

    [Fact]
    public async Task Offline_keeps_serving_the_last_catalogue_and_backs_off()
    {
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        await svc.RefreshAsync(false, default);
        fake.SearchFailure = new MediaDiscoveryFetchException("offline");
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));
        MediaDiscoveryRefreshResultDto r = await svc.RefreshAsync(false, default);
        Assert.Equal("offline_cached", r.Outcome);
        Assert.Equal("offline", r.ErrorCode);
        Assert.Equal(2, r.CandidateCount);
        Assert.Equal(2, store.Load().Candidates.Count);
        Assert.Equal("offline", store.Load().LastErrorCode);
        Assert.Equal("offline_cached", MediaDiscoveryLiveStatus(store));
    }

    [Fact]
    public async Task Failure_after_inspecting_an_updated_repository_preserves_last_successful_candidates_exactly()
    {
        var (svc, fake, store, _, advance) = Make();
        Seed(fake);
        Assert.Equal("ok", (await svc.RefreshAsync(false, default)).Outcome);
        MediaDiscoveryCatalog previous = store.Load();
        MediaRepoSummary changed = fake.SearchByTag["text-to-image"][0];
        changed.Sha = Rev('9');
        fake.ETag = "W/\"changed\"";
        fake.SearchByTag["text-to-image"].Add(Repo("new/fails-late", 1));
        fake.BeforeTree = (repo, _) => repo == "new/fails-late"
            ? Task.FromException(new MediaDiscoveryFetchException("offline")) : Task.CompletedTask;
        advance(MediaDiscoveryService.SuccessCooldown + TimeSpan.FromMinutes(1));

        Assert.Equal("offline_cached", (await svc.RefreshAsync(false, default)).Outcome);
        Assert.Contains("new/fails-late", fake.TreeRepos);
        MediaDiscoveryCatalog actual = store.Load();
        Assert.Equal(previous.LastSuccessUtc, actual.LastSuccessUtc);
        Assert.Equal(previous.Candidates.Select(c => c.Key), actual.Candidates.Select(c => c.Key));
        Assert.DoesNotContain(actual.Candidates, c => c.Revision == Rev('9'));
    }

    private static string MediaDiscoveryLiveStatus(MediaDiscoveryStore store)
    {
        MediaDiscoveryLive.DirectoryOverride = Path.GetDirectoryName(store.FilePath);
        try { return MediaDiscoveryLive.Status().Status; } finally { MediaDiscoveryLive.DirectoryOverride = null; }
    }

    [Fact]
    public async Task Gaming_skips_and_cooldown_prevents_hammering()
    {
        var gaming = Make(gaming: true);
        Seed(gaming.Fake);
        Assert.Equal("skipped_gaming", (await gaming.Svc.RefreshAsync(true, default)).Outcome);
        Assert.Equal(0, gaming.Fake.SearchCalls);

        var (svc, fake, _, _, advance) = Make();
        Seed(fake);
        await svc.RefreshAsync(false, default);
        int calls = fake.SearchCalls;
        Assert.Equal("cooldown", (await svc.RefreshAsync(false, default)).Outcome);
        advance(TimeSpan.FromMinutes(5));
        Assert.Equal("cooldown", (await svc.RefreshAsync(false, default)).Outcome); // automatic: next refresh is hours away
        Assert.Equal(calls, fake.SearchCalls);
        Assert.Equal("ok", (await svc.RefreshAsync(true, default)).Outcome); // an explicit user refresh may go earlier
    }

    [Theory]
    [InlineData("{\"schemaVersion\":99,\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":1,\"accessProofVersion\":1,\"accessProofVersion\":1}")]
    public void Ambiguous_media_catalogue_is_not_available_or_replaced(string json)
    {
        var store = new MediaDiscoveryStore(_dir);
        File.WriteAllText(store.FilePath, json);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Throws<InvalidDataException>(() => store.Save(new MediaDiscoveryCatalog()));
        Assert.Equal(json, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public async Task Corrupt_store_is_reported_not_reset()
    {
        var (svc, fake, store, _, _) = Make();
        Seed(fake);
        File.WriteAllText(store.FilePath, "{ nope");
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.RefreshAsync(true, default));
        Assert.Equal("{ nope", File.ReadAllText(store.FilePath));
    }

    // ---- merged catalogue, ranking, routing, proposals ----

    private MediaCatalogue MergedFor(Action<MediaDiscoveryCatalog> arrange)
    {
        var cat = new MediaDiscoveryCatalog();
        arrange(cat);
        return MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, cat, MediaCompanionRegistry.Shipped);
    }

    private static MediaDiscoveredCandidate Cand(string repo, string file, long downloads, long size = 10 * Gib, string lane = "standard",
        string? evidence = null, long likes = 5, string capability = "image.generate", string family = "z-image", DateTime? modified = null, char rev = 'a') => new()
    {
        Key = MediaDiscoveredCandidate.MakeKey(repo, Rev(rev), "split/" + file), RepoId = repo, Revision = Rev(rev), Path = "split/" + file, FileName = file,
        SizeBytes = size, Sha256 = Sha('7'), Capability = capability, Lane = lane, LaneEvidence = evidence, RegistryFamilyId = family, Precision = "bf16",
        ParametersBillion = 6, License = "apache-2.0", Downloads = downloads, Likes = likes, LastModifiedUtc = modified ?? Now,
        FirstSeenUtc = Now, LastSeenUtc = Now
    };

    private static MediaHardware Hw(double vram = 24, double ram = 64) => new((long)(vram * Gib), (long)(ram * Gib));

    private static MediaCatalogueResponse View(MediaCatalogue c, MediaHardware hw, params string[] installed) =>
        MediaCatalogueView.Build(c, hw, "test", "standard", new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase), _ => null, null, batchObservedUtc: Now);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Colliding_discoveries_never_silently_win_a_checkpoint_basename(bool sameFamily)
    {
        var first = Cand("x/first", "shared_bf16.safetensors", 90_000);
        var conflicting = Cand(sameFamily ? first.RepoId : "y/second", "Shared_bf16.safetensors", 10);
        conflicting.Path = "other/" + conflicting.FileName;
        conflicting.Key = MediaDiscoveredCandidate.MakeKey(conflicting.RepoId, conflicting.Revision, conflicting.Path);
        conflicting.Sha256 = Sha('8');
        var untouched = Cand("x/first", "independent_bf16.safetensors", 20);

        foreach (var rows in new[] { new[] { first, conflicting, untouched }, new[] { conflicting, untouched, first } })
        {
            MediaCatalogue merged = MergedFor(c => c.Candidates.AddRange(rows));
            Assert.Null(merged.FindByFileName(first.FileName));
            Assert.NotNull(merged.FindByFileName(untouched.FileName));
            var offers = View(merged, Hw()).Capabilities.SelectMany(c => c.Entries).Where(v => v.Discovered);
            Assert.Equal(untouched.FileName, Assert.Single(offers).FileName);
        }

        // The separate explicit search still offers exact source review, not a local basename match.
        Assert.True(MediaDiscoveryEndpoints.SearchDto(first).Downloadable);
        Assert.True(MediaDiscoveryEndpoints.SearchDto(conflicting).Downloadable);
        Assert.NotEqual(MediaDiscoveryEndpoints.SearchDto(first).DownloadUrl, MediaDiscoveryEndpoints.SearchDto(conflicting).DownloadUrl);
    }

    [Fact]
    public void Competing_revisions_for_the_same_source_path_are_not_resolved_by_popularity()
    {
        var old = Cand("x/first", "revisioned_bf16.safetensors", 90_000, rev: 'a');
        var other = Cand("x/first", old.FileName, 10, rev: 'b');
        other.Sha256 = Sha('8');
        MediaCatalogue merged = MergedFor(c => c.Candidates.AddRange([old, other]));
        Assert.Null(merged.FindByFileName(old.FileName));
        Assert.DoesNotContain(View(merged, Hw()).Capabilities.SelectMany(c => c.Entries), v => v.Discovered);
    }

    [Fact]
    public void Embedded_entries_win_over_a_discovered_one_with_the_same_file_or_path()
    {
        MediaCatalogue merged = MergedFor(c =>
        {
            c.Candidates.Add(Cand("rando/clone", "z_image_turbo_bf16.safetensors", 999_999)); // same file name as the curated one
            c.Candidates.Add(Cand("rando/new-one", "brand_new.safetensors", 10));
        });
        var all = merged.Families.SelectMany(f => f.Variants).ToList();
        Assert.DoesNotContain(all, v => v.Repository == "rando/clone");
        MediaCatalogueVariant added = Assert.Single(all, v => v.Repository == "rando/new-one");
        Assert.True(added.IsDiscovered);
        Assert.Equal(1, added.Tier);
        Assert.Equal(Rev('a'), added.Revision);
        Assert.Contains("/resolve/" + Rev('a') + "/", added.DownloadUrl);
        Assert.Equal(Sha('7'), added.Sha256);
        Assert.Equal(MediaCatalogue.Shipped.Families.Count + 1, merged.Families.Count);
    }

    [Fact]
    public void Installed_discoveries_use_publisher_evidence_without_claiming_an_artificial_quality_tier()
    {
        var c = MergedFor(cat =>
        {
            cat.Candidates.Add(Cand("r/a", "a_bf16.safetensors", 100, size: 10 * Gib));
            cat.Candidates.Add(Cand("r/b", "b_bf16.safetensors", 200, size: 10 * Gib));
        });
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a_bf16.safetensors", "b_bf16.safetensors" };
        MediaSelection proposed = MediaSelectionEngine.Select(c, "image.generate", "standard", Hw(), installed, _ => double.NaN);
        Assert.Equal("b_bf16.safetensors", proposed.Automatic!.Variant.FileName);
        Assert.Null(proposed.Automatic.LastJobSeconds);
        Assert.Contains("no quality tier claimed", proposed.Explanation);
        Assert.DoesNotContain("declared tier 1", proposed.Explanation);
        MediaRouteResult routed = MediaModelRouter.Route(c, "image.generate", "draft", "Standard", Hw(), installed, _ => 0);
        Assert.Equal("b_bf16.safetensors", routed.ChosenFile);
        Assert.Contains(routed.Trace, row => row.StartsWith("chosen:", StringComparison.Ordinal) && row.EndsWith("tier=not-claimed", StringComparison.Ordinal));

        double? Speed(string file) => file.StartsWith("a_", StringComparison.Ordinal) ? 5 : 12;
        MediaSelection measured = MediaSelectionEngine.Select(c, "image.generate", "standard", Hw(), installed, Speed);
        Assert.Equal("a_bf16.safetensors", measured.Automatic!.Variant.FileName);
        Assert.Contains("last measured job 5", measured.Explanation);
        Assert.Equal("a_bf16.safetensors", MediaModelRouter.Route(c, "image.generate", "draft", "Standard", Hw(), installed, Speed).ChosenFile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Standard_suggestions_require_reviewed_license_metadata_but_keep_the_manual_offer_visible(bool withKnownLicense)
    {
        var restricted = Cand("x/review", "review_bf16.safetensors", 1_000_000);
        restricted.License = "other (publisher terms)";
        var permitted = Cand("x/known", "known_bf16.safetensors", 20);
        MediaCatalogue merged = MergedFor(c =>
        {
            c.Candidates.Add(restricted);
            if (withKnownLicense) c.Candidates.Add(permitted);
        });
        var display = View(merged, Hw());
        var variants = display.Capabilities.Single(c => c.CapabilityId == "image.generate").Entries;
        MediaCatalogueEntryDto manual = variants.Single(v => v.Repository == "x/review");
        Assert.True(manual.Downloadable);
        Assert.False(manual.IsBestProposed);
        Assert.False(manual.IsRecommended);
        Assert.Contains(manual.Evidence, line => line.Contains("licence needs separate review", StringComparison.Ordinal));

        var notices = MediaDiscoveryProposals.Propose(merged, Hw(), new HashSet<string>(), _ => _ => null,
            "standard", new HashSet<string>(), new HashSet<string>(), Now);
        if (withKnownLicense)
        {
            Assert.Equal("x/known", variants.Single(v => v.IsBestProposed).Repository);
            Assert.Equal("x/known", Assert.Single(notices, n => n.Capability == "image.generate").Repo);
        }
        else
        {
            Assert.DoesNotContain(variants, v => v.IsBestProposed);
            Assert.DoesNotContain(notices, n => n.Capability == "image.generate");
        }
    }

    [Fact]
    public void Best_proposed_is_fit_then_popularity_then_recency_and_never_too_large_or_installed()
    {
        MediaCatalogue merged = MergedFor(c =>
        {
            c.Candidates.Add(Cand("a/popular", "popular_bf16.safetensors", 901, size: 10 * Gib));
            c.Candidates.Add(Cand("b/less", "less_bf16.safetensors", 100, size: 10 * Gib));
            c.Candidates.Add(Cand("c/huge", "huge_bf16.safetensors", 5_000_000, size: 40 * Gib)); // too large on 24 GB / 64 GB? 40 GB spills; still ranked after fit
            c.Candidates.Add(Cand("f/wild", "wild_bf16.safetensors", 50, lane: "uncensored", evidence: "tag \"uncensored\""));
        });
        MediaCatalogueCapabilityDto cap = View(merged, Hw()).Capabilities.Single(c => c.CapabilityId == "image.generate");
        var best = cap.Entries.Where(e => e.IsBestProposed).ToList();
        Assert.Equal(2, best.Count); // one per lane
        MediaCatalogueEntryDto std = best.Single(e => e.Lane == "standard");
        Assert.Equal("popular_bf16.safetensors", std.FileName); // fits + most downloads (900, 5 likes) vs tie group; ties resolved below
        Assert.True(std.Discovered);
        Assert.Equal("discovered, not curated", std.SourceLabel);
        Assert.Equal(0, std.DeclaredTier);
        Assert.DoesNotContain("declared tier", std.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("f/wild", best.Single(e => e.Lane == "uncensored").Repository);
        Assert.Equal("tag \"uncensored\"", best.Single(e => e.Lane == "uncensored").LaneEvidence);
        Assert.False(cap.Entries.Single(e => e.Repository == "c/huge").IsBestProposed);
        Assert.All(cap.Entries.Where(e => !e.Discovered), e => Assert.False(e.IsBestProposed));

        // Between equal downloads and likes the more recent repository wins; an installed one is no longer a proposal.
        MediaCatalogue tie = MergedFor(c =>
        {
            c.Candidates.Add(Cand("d/tie-newer", "tie_new.safetensors", 900, modified: Now));
            c.Candidates.Add(Cand("e/tie-older", "tie_old.safetensors", 900, modified: Now.AddDays(-30)));
        });
        Assert.Equal("tie_new.safetensors", View(tie, Hw()).Capabilities.Single(c => c.CapabilityId == "image.generate").Entries.Single(e => e.IsBestProposed).FileName);
        Assert.Equal("tie_old.safetensors", View(tie, Hw(), "tie_new.safetensors").Capabilities.Single(c => c.CapabilityId == "image.generate").Entries.Single(e => e.IsBestProposed).FileName);
    }

    [Fact]
    public void A_better_fit_beats_popularity_and_too_large_is_never_proposed()
    {
        MediaCatalogue merged = MergedFor(c =>
        {
            c.Candidates.Add(Cand("big/popular", "big_pop.safetensors", 9_000_000, size: 28 * Gib)); // spills on 24 GB: offload
            c.Candidates.Add(Cand("small/fits", "small_fit.safetensors", 10, size: 8 * Gib));
        });
        Assert.Equal("small_fit.safetensors", View(merged, Hw(24, 64)).Capabilities.Single(c => c.CapabilityId == "image.generate")
            .Entries.Single(e => e.IsBestProposed).FileName);
        // On a 2 GB GPU nothing fits: no best-proposed claim at all.
        Assert.DoesNotContain(View(merged, Hw(2, 16)).Capabilities.SelectMany(c => c.Entries), e => e.IsBestProposed);
    }

    [Fact]
    public void Discovered_entries_expose_pinned_download_and_listed_sha_and_label()
    {
        MediaCatalogue merged = MergedFor(c => c.Candidates.Add(Cand("x/y", "xy_bf16.safetensors", 5)));
        MediaCatalogueEntryDto e = View(merged, Hw()).Capabilities.SelectMany(c => c.Entries).Single(x => x.Repository == "x/y");
        Assert.True(e.Downloadable);
        Assert.Equal("exact_listing", e.SizeBasis);
        Assert.Equal(10 * Gib, e.SizeBytes);
        Assert.Equal(Rev('a'), e.Revision);
        Assert.Equal(Sha('7'), e.Sha256);
        Assert.Equal("https://huggingface.co/x/y/resolve/" + Rev('a') + "/split/xy_bf16.safetensors", e.DownloadUrl);
        Assert.Contains(e.Evidence, s => s.Contains("not curated"));
    }

    [Fact]
    public void An_installed_discovered_model_is_routed_like_a_catalogue_variant_and_lanes_stay_separate()
    {
        MediaCatalogue merged = MergedFor(c =>
        {
            c.Candidates.Add(Cand("x/anime-z", "animez_bf16.safetensors", 5, lane: "standard"));
            c.Candidates.Add(Cand("w/wild-z", "wildz_bf16.safetensors", 5, lane: "uncensored", evidence: "model card says \"uncensored\""));
        });
        var none = new Func<string, double?>(_ => null);
        var installed = new HashSet<string>(new[] { "animez_bf16.safetensors", "wildz_bf16.safetensors" }, StringComparer.OrdinalIgnoreCase);

        MediaRouteResult std = MediaModelRouter.Route(merged, "image.generate", "a cat", "Standard", Hw(), installed, none, _ => true);
        Assert.Equal("ok", std.Code);
        Assert.Equal("animez_bf16.safetensors", std.ChosenFile);

        MediaRouteResult unc = MediaModelRouter.Route(merged, "image.generate", "a cat", "Uncensored", Hw(), installed, none, _ => true);
        Assert.Equal("wildz_bf16.safetensors", unc.ChosenFile);

        // Not installed: a discovered model is only a proposal, never routed.
        MediaRouteResult nothing = MediaModelRouter.Route(merged, "image.generate", "a cat", "Standard", Hw(), new HashSet<string>(), none, _ => true);
        Assert.Equal("no_installed_model", nothing.Code);
    }

    [Fact]
    public void Proposals_are_made_only_for_discovered_models_that_fit_better_and_never_download()
    {
        MediaCatalogue merged = MergedFor(c => c.Candidates.Add(Cand("x/y", "xy_bf16.safetensors", 1234, likes: 77)));
        Func<string, Func<string, double?>> speed = _ => _ => null;
        // The curated catalogue has proposals of its own for image.generate; covering the capability leaves only discovered gaps.
        var all = MediaDiscoveryProposals.Propose(merged, Hw(), new HashSet<string>(), speed, "standard", new HashSet<string>(), new HashSet<string>(), Now);
        MaintenanceProposal p = Assert.Single(all, x => x.Capability == "image.generate");
        Assert.Equal("media_candidate", p.Kind);
        Assert.Contains("candidate for this PC", p.Reason);
        Assert.DoesNotContain("better than installed", p.Reason);
        Assert.Contains("1,234 downloads", p.Reason, StringComparison.Ordinal);
        Assert.Contains("discovered, not curated", p.Detail);
        Assert.Contains("nothing is downloaded", p.Detail);
        Assert.Equal("x/y", p.Repo);
        Assert.Equal(Rev('a'), p.Revision);

        Assert.Empty(MediaDiscoveryProposals.Propose(merged, Hw(), new HashSet<string>(), speed, "standard", new HashSet<string> { "image.generate" }, new HashSet<string>(), Now));
        Assert.Empty(MediaDiscoveryProposals.Propose(merged, Hw(), new HashSet<string>(), speed, "uncensored", new HashSet<string>(), new HashSet<string>(), Now));
        // Already installed: no proposal.
        Assert.DoesNotContain(MediaDiscoveryProposals.Propose(merged, Hw(), new HashSet<string> { "xy_bf16.safetensors" }, speed, "standard", new HashSet<string>(), new HashSet<string>(), Now),
            x => x.Capability == "image.generate");
        // An installed model that already fits as well is not "better".
        var installedFits = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "z_image_turbo_nvfp4.safetensors" };
        Assert.DoesNotContain(MediaDiscoveryProposals.Propose(merged, Hw(), installedFits, speed, "standard", new HashSet<string>(), new HashSet<string>(), Now),
            x => x.Capability == "image.generate");
    }

    [Theory]
    [InlineData("fresh", "x/current")]
    [InlineData("later", null)]
    [InlineData("historical", null)]
    [InlineData("pinned", "x/backup")]
    [InlineData("format", "x/backup")]
    [InlineData("installed current", null)]
    [InlineData("installed historical", "x/current")]
    [InlineData("explicit lane", "x/alternate")]
    public void Maintenance_feed_only_suggests_current_publisher_offers_without_inventing_a_speed_comparison(
        string scenario, string? expected)
    {
        var current = Cand("x/current", scenario == "format" ? "current_int8_convrot.safetensors" : "current_bf16.safetensors", 2000);
        var fallback = Cand("x/backup", "backup_bf16.safetensors", 100);
        var older = Cand("x/historical", "old_bf16.safetensors", 5000);
        older.LastSeenUtc = Now.AddMinutes(-1);
        var alternate = Cand("x/alternate", "alternate_bf16.safetensors", 4000, lane: "uncensored");
        if (scenario == "later") current.LastSeenUtc = Now.AddMinutes(1);
        if (scenario == "historical") current.LastSeenUtc = Now.AddMinutes(-1);
        if (scenario == "pinned") current.Sha256 = null;
        MediaCatalogue merged = MergedFor(c =>
        {
            c.Candidates.Add(current);
            c.Candidates.Add(older);
            c.Candidates.Add(alternate);
            if (scenario is "format" or "pinned") c.Candidates.Add(fallback);
        });
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scenario == "installed current") files.Add(current.FileName);
        if (scenario == "installed historical") files.Add(older.FileName);

        var notices = MediaMaintenanceProposals.ProposeCurrentPublisherOffers(merged, Hw(), files,
            scenario == "explicit lane" ? "uncensored" : "standard", Now);

        if (expected is null) Assert.Empty(notices);
        else
        {
            var proposal = Assert.Single(notices);
            Assert.Equal(expected, proposal.Repo);
            Assert.Equal(Rev('a'), proposal.Revision);
            Assert.DoesNotContain("better than installed", proposal.Reason);
            Assert.Contains("nothing is downloaded", proposal.Detail);
        }
    }

    // ---- effective catalogue + store ----

    [Fact]
    public void Live_catalogue_is_curated_only_without_a_file_and_degrades_on_corruption()
    {
        MediaDiscoveryLive.DirectoryOverride = _dir;
        try
        {
            Assert.Same(MediaCatalogue.Shipped, MediaDiscoveryLive.Effective());
            var store = new MediaDiscoveryStore(_dir);
            var cat = new MediaDiscoveryCatalog { LastSuccessUtc = Now };
            cat.Candidates.Add(Cand("x/y", "xy_bf16.safetensors", 5));
            store.Save(cat);
            Assert.Contains(MediaDiscoveryLive.Effective().Families.SelectMany(f => f.Variants), v => v.Repository == "x/y");
            File.WriteAllText(store.FilePath, "{ nope");
            Assert.Same(MediaCatalogue.Shipped, MediaDiscoveryLive.Effective());
        }
        finally { MediaDiscoveryLive.DirectoryOverride = null; }
    }

    [Fact]
    public void Snapshot_reuses_unchanged_data_and_invalidates_on_an_equal_stamp_replacement()
    {
        MediaDiscoveryLive.DirectoryOverride = _dir;
        try
        {
            var store = new MediaDiscoveryStore(_dir);
            var cat = new MediaDiscoveryCatalog { LastSuccessUtc = Now };
            cat.Candidates.Add(Cand("x/a", "xa_bf16.safetensors", 5));
            store.Save(cat);
            DateTime stamp = File.GetLastWriteTimeUtc(store.FilePath);
            MediaDiscoveryLive.Snapshot first = MediaDiscoveryLive.ReadSnapshot();
            Assert.Same(first, MediaDiscoveryLive.ReadSnapshot());

            cat.Candidates.Clear();
            cat.Candidates.Add(Cand("x/b", "xb_bf16.safetensors", 5));
            store.Save(cat);
            File.SetLastWriteTimeUtc(store.FilePath, stamp);

            MediaDiscoveryLive.Snapshot second = MediaDiscoveryLive.ReadSnapshot();
            Assert.NotSame(first, second);
            Assert.Equal(Now, second.Status.LastSuccess);
            Assert.Contains(second.Catalogue.Families.SelectMany(f => f.Variants), v => v.Repository == "x/b");
            Assert.DoesNotContain(second.Catalogue.Families.SelectMany(f => f.Variants), v => v.Repository == "x/a");
        }
        finally { MediaDiscoveryLive.DirectoryOverride = null; }
    }

    [Fact]
    public void Discovered_downloads_and_new_proposals_require_a_current_row_with_an_exact_file_pin()
    {
        var old = Cand("x/old", "old_bf16.safetensors", 90_000);
        old.LastSeenUtc = Now.AddMinutes(-60);
        old.FirstSeenUtc = old.LastSeenUtc;
        var unsigned = Cand("x/no-sha", "missing_sha_bf16.safetensors", 99_000);
        unsigned.Sha256 = null;
        var fresh = Cand("x/fresh", "fresh_bf16.safetensors", 400);
        MediaCatalogue merged = MergedFor(c => c.Candidates.AddRange([old, unsigned, fresh]));

        var view = MediaCatalogueView.Build(merged, Hw(), "test", "standard", new HashSet<string>(), _ => null,
            discoveredUsable: true, batchObservedUtc: Now);
        var entries = view.Capabilities.SelectMany(c => c.Entries).Where(v => v.Discovered).ToDictionary(v => v.Repository);
        Assert.True(entries["x/fresh"].Downloadable);
        Assert.True(entries["x/fresh"].IsBestProposed);
        foreach (string repo in new[] { "x/old", "x/no-sha" })
        {
            Assert.False(entries[repo].Downloadable);
            Assert.False(entries[repo].IsBestProposed);
            Assert.False(entries[repo].IsRecommended);
            Assert.Empty(entries[repo].DownloadUrl);
        }

        view = MediaCatalogueView.Build(merged, Hw(), "test", "standard", new HashSet<string>(), _ => null,
            discoveredUsable: false, batchObservedUtc: Now);
        Assert.All(view.Capabilities.SelectMany(c => c.Entries).Where(v => v.Discovered), v =>
        {
            Assert.False(v.Downloadable);
            Assert.False(v.IsBestProposed);
        });

        var noWitness = MediaCatalogueView.Build(merged, Hw(), "test", "standard", new HashSet<string>(),
            _ => null, discoveredUsable: true);
        Assert.All(noWitness.Capabilities.SelectMany(c => c.Entries).Where(v => v.Discovered),
            v => Assert.False(v.Downloadable || v.IsBestProposed));

        var proposals = MediaDiscoveryProposals.Propose(merged, Hw(), new HashSet<string>(), _ => _ => null,
            "standard", new HashSet<string>(), new HashSet<string>(), Now);
        Assert.Equal("x/fresh", Assert.Single(proposals).Repo);
    }

    [Fact]
    public void Later_explicit_search_rows_remain_visible_without_inheriting_the_previous_batch_offer()
    {
        MediaDiscoveryLive.DirectoryOverride = _dir;
        try
        {
            var store = new MediaDiscoveryStore(_dir);
            var cat = new MediaDiscoveryCatalog { LastSuccessUtc = Now };
            var later = Cand("x/later", "later_bf16.safetensors", 99);
            later.LastSeenUtc = Now.AddSeconds(1);
            cat.Candidates.AddRange([Cand("x/current", "current_bf16.safetensors", 3), later]);
            store.Save(cat);

            var snapshot = MediaDiscoveryLive.ReadEffectiveSnapshot();
            Assert.Equal(Now, snapshot.Status.LastSuccess);
            var view = MediaCatalogueView.Build(snapshot.Catalogue, Hw(), "test", "standard",
                new HashSet<string>(), _ => null, discoveredUsable: true, batchObservedUtc: snapshot.Status.LastSuccess);
            var variants = view.Capabilities.SelectMany(c => c.Entries).Where(v => v.Discovered).ToDictionary(v => v.Repository);
            Assert.Equal(2, variants.Count);
            Assert.True(variants["x/current"].Downloadable);
            Assert.False(variants["x/later"].Downloadable);
            Assert.False(variants["x/later"].IsBestProposed);
        }
        finally { MediaDiscoveryLive.DirectoryOverride = null; }
    }

    [Fact]
    public void Store_rejects_uncensored_without_evidence_and_unknown_schema()
    {
        var store = new MediaDiscoveryStore(_dir);
        var cat = new MediaDiscoveryCatalog();
        cat.Candidates.Add(Cand("x/y", "xy_bf16.safetensors", 5, lane: "uncensored", evidence: null));
        Assert.Throws<InvalidDataException>(() => store.Save(cat));
        Assert.Throws<InvalidDataException>(() => store.Save(new MediaDiscoveryCatalog { SchemaVersion = 2 }));
    }

    // ---- real provider against a stub transport (still no network) ----

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Requests.Add(request); return Task.FromResult(respond(request)); }
    }

    [Theory]
    [InlineData("automatic-speech-recognition", false)]
    [InlineData("text-to-speech", false)]
    [InlineData("image-to-3d", false)]
    [InlineData("depth-estimation", false)]
    [InlineData("text-to-image", true)]
    [InlineData("  ", true)]
    [InlineData(null, true)]
    public async Task Live_keyword_search_never_infers_visual_over_an_explicit_publisher_pipeline(
        string? pipeline, bool admitsExistingVisualCandidate)
    {
        const string repo = "synthetic/z-image-turbo";
        var row = new Dictionary<string, object>
        {
            ["id"] = repo, ["sha"] = Rev('a'), ["private"] = false, ["disabled"] = false,
            ["gated"] = false, ["downloads"] = 120, ["tags"] = new[] { "license:apache-2.0", "z-image" }
        };
        if (pipeline is not null) row["pipeline_tag"] = pipeline;
        byte[] header = HeaderBytes(ZImageTensors);
        byte[] encoded = new byte[8 + header.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(encoded, (ulong)header.Length);
        header.CopyTo(encoded.AsSpan(8));
        var transport = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models")
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new[] { row })) };
            if (path.StartsWith("/api/models/" + repo + "/tree/", StringComparison.Ordinal))
            {
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new[]
                    {
                        new { type = "file", size = 10 * Gib, path = "split_files/diffusion_models/z_image_bf16.safetensors",
                            lfs = new { oid = Sha('b'), size = 10 * Gib } }
                    }))
                };
            }
            if (path.StartsWith("/" + repo + "/resolve/", StringComparison.Ordinal))
            {
                var range = request.Headers.Range!.Ranges.Single();
                long first = range.From!.Value, last = range.To!.Value;
                var reply = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(encoded.AsSpan((int)first, (int)(last - first + 1)).ToArray())
                };
                reply.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(first, last, 10 * Gib);
                return reply;
            }
            Assert.EndsWith("/README.md", path);
            return new(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(transport);
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet.json"));
        internet.SetEnabled(true);
        var store = new MediaDiscoveryStore(_dir);
        var provider = new HuggingFaceMediaDiscoveryProvider(client, "https://huggingface.co");
        var svc = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, () => Now,
            internetSettings: internet);

        var result = await svc.SearchLiveDetailedAsync("z image", default);
        int assetReads = transport.Requests.Count(request => request.RequestUri!.AbsolutePath != "/api/models");
        if (!admitsExistingVisualCandidate)
        {
            Assert.Equal((0, 0, 0), (assetReads, result.Candidates.Count, store.Load().Candidates.Count));
            Assert.Equal("empty", result.Status);
            return;
        }

        Assert.Equal(4, assetReads); // Exact tree, two bounded headers, and the model card.
        Assert.Equal("ok", result.Status);
        Assert.Equal("image.generate", Assert.Single(result.Candidates).Capability);
        var saved = Assert.Single(store.Load().Candidates);
        Assert.Equal(Rev('a'), saved.Revision);
        Assert.Equal(Sha('b'), saved.Sha256);
        Assert.Equal(120, saved.Downloads);
    }

    [Fact]
    public async Task Provider_reads_only_the_safetensors_header_with_two_range_requests_and_follows_a_hf_redirect()
    {
        byte[] json = HeaderBytes(ZImageTensors);
        byte[] prefix = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(prefix, (ulong)json.Length);
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.Host == "huggingface.co")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://us.aws.cdn.hf.co/xet/abc");
                return redirect;
            }
            Assert.Equal("us.aws.cdn.hf.co", req.RequestUri.Host);
            var range = req.Headers.Range!.Ranges.Single();
            byte[] all = prefix.Concat(json).ToArray();
            byte[] slice = all.Skip((int)range.From!.Value).Take((int)(range.To!.Value - range.From.Value + 1)).ToArray();
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                range.From!.Value, range.To!.Value, 10 * Gib);
            return response;
        });
        var provider = new HuggingFaceMediaDiscoveryProvider(new HttpClient(handler), "https://huggingface.co");
        SafetensorsHeader header = await provider.ReadSafetensorsHeaderAsync("good/z-image-fine", Rev('a'), "split_files/z.safetensors", 10 * Gib, default);
        Assert.Equal("z-image", MediaFamilyDetector.Detect(header, MediaCompanionRegistry.Shipped).FamilyId);
        var ranges = handler.Requests.Where(r => r.Headers.Range != null).Select(r => r.Headers.Range!.Ranges.Single()).ToList();
        Assert.Equal(new long[] { 0, 8 }, ranges.Select(r => r.From!.Value).Distinct().ToArray());
        Assert.Equal(7, ranges[0].To);
        Assert.Contains(handler.Requests, r => r.RequestUri!.Host == "us.aws.cdn.hf.co");
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task Provider_refuses_a_redirect_to_a_foreign_host_and_a_server_that_ignores_range()
    {
        var evil = new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://evil.example/payload");
            return r;
        });
        var provider = new HuggingFaceMediaDiscoveryProvider(new HttpClient(evil), "https://huggingface.co");
        var ex = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() => provider.ReadSafetensorsHeaderAsync("a/b", Rev('a'), "x.safetensors", 1000, default));
        Assert.Equal("unsafe_redirect", ex.Code);

        var noRange = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) });
        var p2 = new HuggingFaceMediaDiscoveryProvider(new HttpClient(noRange), "https://huggingface.co");
        ex = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() => p2.ReadSafetensorsHeaderAsync("a/b", Rev('a'), "x.safetensors", 1000, default));
        Assert.Equal("range_not_supported", ex.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes 1-8/1000")]
    [InlineData("bytes 0-7/2000")]
    [InlineData("bytes 0-7/*")]
    public async Task Provider_refuses_a_mislabeled_range_before_treating_bytes_as_a_model_header(string? label)
    {
        var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent(new byte[8]) };
            if (label != null) response.Content.Headers.TryAddWithoutValidation("Content-Range", label);
            return response;
        });
        var provider = new HuggingFaceMediaDiscoveryProvider(new HttpClient(handler), "https://huggingface.co");
        var ex = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            provider.ReadSafetensorsHeaderAsync("a/b", Rev('a'), "x.safetensors", 1000, default));
        Assert.Equal("bad_range_response", ex.Code);
        Assert.Contains("published file size", ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Publisher_requests_refuse_invalid_repository_file_or_floating_revision_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("The refused request should not be sent."));
        var provider = new HuggingFaceMediaDiscoveryProvider(new HttpClient(handler), "https://huggingface.co");
        var badRepo = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            provider.ListFilesAsync("no-namespace", Rev('a'), default));
        Assert.Equal("invalid_repository_revision", badRepo.Code);
        var floating = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            provider.GetModelCardAsync("a/b", "main", default));
        Assert.Equal("invalid_repository_revision", floating.Code);
        var badPath = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            provider.ReadSafetensorsHeaderAsync("a/b", Rev('a'), "/outside.safetensors", 100, default));
        Assert.Equal("invalid_file_identity", badPath.Code);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(true, false, "unexpected_tree_page")]
    [InlineData(false, false, "incomplete_tree")]
    [InlineData(false, true, "conflicting_tree_file")]
    public async Task Tree_listing_refuses_a_moved_page_an_incomplete_listing_or_conflicting_file(
        bool moved, bool conflict, string code)
    {
        int calls = 0;
        var handler = new StubHandler(req =>
        {
            calls++;
            Assert.Contains("/api/models/a/b/tree/", req.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[{\"type\":\"file\",\"path\":\"weights.safetensors\",\"size\":" + (conflict ? calls : 1) + "}]")
            };
            string next = moved ? "https://huggingface.co/api/models/a/other/tree/" + Rev('a')
                : req.RequestUri.AbsolutePath + "?recursive=true&cursor=" + calls;
            response.Headers.TryAddWithoutValidation("Link", "<" + next + ">; rel=\"next\"");
            return response;
        });
        var provider = new HuggingFaceMediaDiscoveryProvider(new HttpClient(handler), "https://huggingface.co");
        var ex = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() => provider.ListFilesAsync("a/b", Rev('a'), default));
        Assert.Equal(code, ex.Code);
        Assert.Equal(moved ? 1 : conflict ? 2 : HuggingFaceMediaDiscoveryProvider.MaxTreePages, calls);
    }

    [Fact]
    public void Tree_listing_accepts_modern_sha256_and_refuses_conflicting_hash_fields()
    {
        string file = "[{\"type\":\"file\",\"path\":\"weights.safetensors\",\"size\":1,\"lfs\":{\"sha256\":\"" + Sha('b') + "\"}}]";
        Assert.Equal(Sha('b'), Assert.Single(HuggingFaceMediaDiscoveryProvider.ParseTree(file)).Sha256);
        string conflicting = file.Replace("\"sha256\":", "\"oid\":\"" + Sha('c') + "\",\"sha256\":", StringComparison.Ordinal);
        Assert.Equal("conflicting_tree_file", Assert.Throws<MediaDiscoveryFetchException>(() =>
            HuggingFaceMediaDiscoveryProvider.ParseTree(conflicting)).Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Provider_search_validates_only_a_single_page_and_refetches_a_bounded_multi_page_query(int limit)
    {
        bool refreshed = false;
        int conditionalRequests = 0;
        var handler = new StubHandler(req =>
        {
            bool laterPage = req.RequestUri!.Query.Contains("cursor");
            if (req.Headers.TryGetValues("If-None-Match", out var inm) && inm.Single() == "W/\"first\"" && !laterPage)
            {
                conditionalRequests++;
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            string body = laterPage && refreshed
                ? SearchJson.Replace("someone/gated-thing", "someone/replacement", StringComparison.Ordinal)
                : SearchJson;
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(laterPage ? "\"second\"" : "\"first\"", true);
            resp.Headers.TryAddWithoutValidation("Link", "<https://huggingface.co/api/models?cursor=zzz>; rel=\"next\"");
            return resp;
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceMediaDiscoveryProvider(http, "https://huggingface.co");
        var query = new MediaSearchQuery("text-to-image", "downloads", new[] { "safetensors" }, limit);
        MediaSearchPage first = await provider.SearchAsync(query, null, default);
        Assert.False(first.NotModified);
        Assert.Equal(2 * limit, first.Repos.Count);
        Assert.Equal(limit, handler.Requests.Count);
        Assert.Equal("/api/models", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Contains("pipeline_tag=text-to-image", handler.Requests[0].RequestUri!.Query);
        Assert.Contains("limit=50", handler.Requests[0].RequestUri!.Query);

        refreshed = true;
        // A persisted legacy multi-page cache may still carry the page-one ETag.
        MediaSearchPage second = await provider.SearchAsync(query, "W/\"first\"", default);
        if (limit == 1)
        {
            Assert.True(second.NotModified);
            Assert.Equal("W/\"first\"", first.ETag);
            Assert.Equal(1, conditionalRequests);
            Assert.Equal(2, handler.Requests.Count);
        }
        else
        {
            Assert.False(second.NotModified);
            Assert.Null(first.ETag);
            Assert.Null(second.ETag);
            Assert.Equal(0, conditionalRequests);
            Assert.Equal(4, handler.Requests.Count);
            Assert.Contains(second.Repos, row => row.Id == "someone/replacement");
        }
    }

    [Fact]
    public async Task Provider_search_rejects_an_unsolicited_304_without_advancing_the_multi_page_query()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceMediaDiscoveryProvider(http, "https://huggingface.co");
        var query = new MediaSearchQuery("text-to-image", "downloads", new[] { "safetensors" }, 2);

        var ex = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            provider.SearchAsync(query, "W/\"legacy\"", default));

        Assert.Equal("unverified_search_not_modified", ex.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void Provider_rejects_an_unsafe_endpoint_override()
    {
        Assert.Throws<MediaDiscoveryFetchException>(() => new HuggingFaceMediaDiscoveryProvider(new HttpClient(), "http://example.com"));
        _ = new HuggingFaceMediaDiscoveryProvider(new HttpClient(), "http://127.0.0.1:5999");
    }

    // ---- maintenance gating ----

    private AutoMaintenanceService Maintenance(Func<CancellationToken, Task<MediaDiscoveryRefreshResultDto>> refresh, bool gaming, bool? battery, bool enabled = true)
    {
        var svc = new AutoMaintenanceService(new AutoMaintenanceStore(_dir), new AutoMaintenanceDependencies
        {
            Probe = _ => Task.FromException<HardwareSnapshot>(new InvalidOperationException("no probe in test")),
            ListInstalledModels = () => Array.Empty<ManagedModelInfo>(),
            AutoAssign = (_, _) => new RoleAutoAssignResponse(),
            HasRoleAssignment = () => true,
            RefreshDiscovery = _ => Task.FromResult(new ModelDiscoveryRefreshResult { Outcome = "refreshed" }),
            DiscoveryCandidates = () => Array.Empty<ModelDiscoveryCandidate>(),
            CheckRuntimeUpdates = _ => Task.FromResult<IReadOnlyList<RuntimeUpdateObservation>>(Array.Empty<RuntimeUpdateObservation>()),
            PendingManagedRuntimeUpdates = () => new List<(string, string)>(),
            IsGamingActive = () => gaming,
            UtcNow = () => Now,
            RefreshMediaDiscovery = refresh,
            IsOnBattery = () => battery,
            SuggestMedia = () => new[] { new MaintenanceProposal { Key = "k", Detail = "d", Capability = "image.generate" } }
        });
        svc.UpdateSettings(null, null, keepRuntimesUpdated: true);   // online discovery runs only with the person's consent
        if (!enabled) svc.UpdateSettings(false, null);
        return svc;
    }

    [Fact]
    public async Task Maintenance_refreshes_discovery_but_only_proposes_and_honours_the_gates()
    {
        int calls = 0;
        Task<MediaDiscoveryRefreshResultDto> Refresh(CancellationToken _) { calls++; return Task.FromResult(new MediaDiscoveryRefreshResultDto { Outcome = "ok" }); }

        MaintenanceReport ok = await Maintenance(Refresh, gaming: false, battery: false).RunAsync("interval", default);
        Assert.Equal(1, calls);
        Assert.Contains(ok.Proposals, p => p.Kind == "media_candidate");

        await Maintenance(Refresh, gaming: false, battery: true).RunAsync("interval", default);
        Assert.Equal(1, calls); // on battery: skipped
        await Maintenance(Refresh, gaming: false, battery: true).RunAsync("manual", default);
        Assert.Equal(2, calls); // the user asked for this check

        await Maintenance(Refresh, gaming: true, battery: false).RunAsync("manual", default);
        Assert.Equal(2, calls); // Gaming hard-off
        await Maintenance(Refresh, gaming: false, battery: false, enabled: false).RunAsync("interval", default);
        Assert.Equal(2, calls); // setting disabled
    }

    [Fact]
    public async Task Offline_discovery_never_fails_the_maintenance_pass()
    {
        var report = await Maintenance(_ => Task.FromResult(new MediaDiscoveryRefreshResultDto { Outcome = "offline_cached", ErrorCode = "offline" }), false, false)
            .RunAsync("interval", default);
        Assert.Contains(report.Changes, c => c.StartsWith("media_discovery: offline_cached"));
        Assert.DoesNotContain(report.Errors, e => e.Contains("media_discovery"));
        var thrown = await Maintenance(_ => throw new HttpRequestException("boom"), false, false).RunAsync("interval", default);
        Assert.DoesNotContain(thrown.Errors, e => e.Contains("media_discovery"));
    }

    // ---- live smoke (read-only, off by default) ----

    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PARUX_LIVE_HF_SMOKE") != "1")
                Skip = "Live Hugging Face smoke test; set PARUX_LIVE_HF_SMOKE=1 to run (read-only, a handful of GETs).";
        }
    }

    [LiveFact]
    public async Task Live_smoke_parses_real_hugging_face_json_and_reads_a_real_header()
    {
        var provider = new HuggingFaceMediaDiscoveryProvider();
        MediaSearchPage page = await provider.SearchAsync(new MediaSearchQuery("text-to-image", "downloads", new[] { "safetensors" }, 1), null, default);
        Assert.NotEmpty(page.Repos);
        Assert.All(page.Repos, r => Assert.False(string.IsNullOrEmpty(r.Id)));
        Console.WriteLine($"LIVE search: {page.Repos.Count} repos, etag={page.ETag}, first={page.Repos[0].Id} dl={page.Repos[0].Downloads} sha={page.Repos[0].Sha} lic={page.Repos[0].License}");

        const string repo = "Comfy-Org/Z-Image-Turbo", rev = "6fc90a3b1b653e935a0d175e260736de25b84df5";
        IReadOnlyList<MediaRepoFile> tree = await provider.ListFilesAsync(repo, rev, default);
        MediaRepoFile file = tree.Single(f => f.Path.EndsWith("z_image_turbo_nvfp4.safetensors"));
        Assert.Equal(4509509600, file.SizeBytes);
        Assert.Equal("a553c889dbcb910de4c98293237573219a37007c1074a3f04576646a088bd5c8", file.Sha256);
        SafetensorsHeader header = await provider.ReadSafetensorsHeaderAsync(repo, rev, file.Path, file.SizeBytes, default);
        MediaFamilyDetection det = MediaFamilyDetector.Detect(header, MediaCompanionRegistry.Shipped);
        Console.WriteLine($"LIVE header: {header.Tensors.Count} tensors, family={det.FamilyId}, precision={MediaDiscoveryService.DominantPrecision(header)}, params={MediaDiscoveryService.ParameterBillions(header)}B");
        Assert.Equal("z-image", det.FamilyId);
    }

    [LiveFact]
    public async Task Live_keyword_search_qwen_image_2_1_finishes_within_the_budget_for_both_lanes()
    {
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet-live-real"));
        internet.SetEnabled(true);
        var svc = new MediaDiscoveryService(new HuggingFaceMediaDiscoveryProvider(), new MediaDiscoveryStore(_dir), MediaCompanionRegistry.Shipped,
            internetSettings: internet);
        foreach (string query in new[] { "Qwen-Image-2.1", "z-image turbo" })
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            MediaDiscoveryService.LiveSearchResult r = await svc.SearchLiveDetailedAsync(query, default);
            long firstMs = sw.ElapsedMilliseconds;
            sw.Restart();
            MediaDiscoveryService.LiveSearchResult again = await svc.SearchLiveDetailedAsync(query, default); // the other lane asks the same query
            long secondMs = sw.ElapsedMilliseconds;
            Console.WriteLine($"LIVE search '{query}': status={r.Status} ms={firstMs} second={again.Status} ms={secondMs} msg={r.Message}");
            foreach (var c in r.Candidates)
                Console.WriteLine($"LIVE hit {c.Lane} {c.Capability} {c.RegistryFamilyId} {c.RepoId} {c.Path} {c.SizeBytes / 1e9:0.0}GB {c.Precision}");
            Assert.True(firstMs < (MediaDiscoveryService.LiveSearchBudget + TimeSpan.FromSeconds(5)).TotalMilliseconds, "search must finish within its budget");
            Assert.NotEqual("search_failed", r.Status);
        }
    }

    [LiveFact]
    public async Task Live_full_refresh_into_a_temp_store()
    {
        var store = new MediaDiscoveryStore(_dir);
        var svc = new MediaDiscoveryService(new HuggingFaceMediaDiscoveryProvider(), store, MediaCompanionRegistry.Shipped);
        MediaDiscoveryRefreshResultDto r = await svc.RefreshAsync(true, default);
        Console.WriteLine($"LIVE refresh: {r.Outcome} candidates={r.CandidateCount} inspected={r.RepositoriesInspected} rejected={r.RepositoriesRejected} error={r.ErrorCode}");
        MediaDiscoveryCatalog cat = store.Load();
        foreach (var o in cat.Inspected.GroupBy(i => i.Outcome).OrderByDescending(g => g.Count()))
            Console.WriteLine($"LIVE outcome {o.Key}: {o.Count()}");
        foreach (var c in cat.Candidates.OrderBy(c => c.Capability).ThenBy(c => c.Lane).ThenByDescending(c => c.Downloads))
            Console.WriteLine($"LIVE cand {c.Capability} {c.Lane} {c.RegistryFamilyId} {c.RepoId} {c.FileName} {c.SizeBytes / 1e9:0.0}GB {c.Precision} dl={c.Downloads} lic={c.License} ev={c.LaneEvidence}");
        MediaCatalogue merged = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, cat, MediaCompanionRegistry.Shipped);
        MediaCatalogueResponse view = MediaCatalogueView.Build(merged, Hw(), "test", "standard", new HashSet<string>(), _ => null, null, batchObservedUtc: cat.LastSuccessUtc);
        foreach (var e in view.Capabilities.SelectMany(c => c.Entries).Where(e => e.IsBestProposed))
            Console.WriteLine($"LIVE best {e.CapabilityId} {e.Lane}: {e.Title} fit={e.FitClass}");
        Assert.Equal("ok", r.Outcome);
    }
}
