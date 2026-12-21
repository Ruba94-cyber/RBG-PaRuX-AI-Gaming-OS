using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Services;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Search sort and per-repository quant grouping. The Hugging Face listing is answered by a fake handler,
/// so these tests need no network. They pin the sort the server asks for, the order it returns, and that a
/// split set is one quant choice per repository with its parts counted once and its projector left out.
/// </summary>
public sealed class ModelSearchSortTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("relevance", null)]
    [InlineData("Downloads", "downloads")]
    [InlineData(" likes ", "likes")]
    public void Known_sort_keys_normalise_and_an_empty_key_keeps_the_listing_order(string? requested, string? expected)
    {
        Assert.Equal(expected, ModelDownloadService.NormalizeSearchSort(requested));
    }

    [Fact]
    public void An_unknown_sort_key_is_refused_rather_than_ignored()
    {
        Assert.Throws<InvalidDataException>(() => ModelDownloadService.NormalizeSearchSort("stars"));
    }

    [Fact]
    public async Task Sorting_by_downloads_asks_the_listing_for_it_and_returns_the_rows_by_downloads()
    {
        var handler = new ListingHandler(Listing(
            Repo("org/small", downloads: 10, likes: 1, ("model-Q8_0.gguf", 100)),
            Repo("org/big", downloads: 500, likes: 5, ("model-Q4_K_M.gguf", 50))));
        var service = new ModelDownloadService(new HttpClient(handler));

        List<ModelSearchResult> rows = await service.SearchAsync("model", 15, CancellationToken.None, "downloads");

        Assert.Contains("sort=downloads&direction=-1", handler.LastUrl);
        Assert.Equal(new[] { "org/big", "org/small" }, rows.Select(r => r.RepoId));
    }

    [Fact]
    public async Task Sorting_by_likes_returns_the_most_liked_repository_first_even_when_the_listing_disagrees()
    {
        var handler = new ListingHandler(Listing(
            Repo("org/a", downloads: 900, likes: 2, ("a-Q8_0.gguf", 100)),
            Repo("org/b", downloads: 1, likes: 40, ("b-Q8_0.gguf", 100))));
        var service = new ModelDownloadService(new HttpClient(handler));

        List<ModelSearchResult> rows = await service.SearchAsync("model", 15, CancellationToken.None, "likes");

        Assert.Contains("sort=likes&direction=-1", handler.LastUrl);
        Assert.Equal(new[] { "org/b", "org/a" }, rows.Select(r => r.RepoId));
    }

    [Fact]
    public async Task Relevance_keeps_the_listing_order_and_sends_no_sort_parameter()
    {
        var handler = new ListingHandler(Listing(
            Repo("org/small", downloads: 10, likes: 1, ("model-Q8_0.gguf", 100)),
            Repo("org/big", downloads: 500, likes: 5, ("model-Q4_K_M.gguf", 50))));
        var service = new ModelDownloadService(new HttpClient(handler));

        List<ModelSearchResult> rows = await service.SearchAsync("model", 15, CancellationToken.None, null);

        Assert.DoesNotContain("sort=", handler.LastUrl);
        Assert.Equal(new[] { "org/small", "org/big" }, rows.Select(r => r.RepoId));
    }

    [Fact]
    public async Task An_unknown_sort_is_refused_before_any_request_is_sent()
    {
        var handler = new ListingHandler(Listing());
        var service = new ModelDownloadService(new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.SearchAsync("model", 15, CancellationToken.None, "stars"));
        Assert.Null(handler.LastUrl);
    }

    [Fact]
    public async Task A_split_set_is_one_quant_choice_and_its_projector_is_not_a_choice()
    {
        var handler = new ListingHandler(Listing(Repo("org/vision", downloads: 1, likes: 0,
            ("Q4_K_M/model-00001-of-00002.gguf", 100),
            ("Q4_K_M/model-00002-of-00002.gguf", 50),
            ("Q8_0/model-Q8_0.gguf", 300),
            ("mmproj-model-f16.gguf", 10))));
        var service = new ModelDownloadService(new HttpClient(handler));

        ModelSearchResult row = Assert.Single(await service.SearchAsync("vision", 15, CancellationToken.None));

        Assert.Equal(2, row.QuantChoices.Count);
        ModelQuantChoice q4 = row.QuantChoices.Single(c => c.Quantization == "Q4_K_M");
        Assert.True(q4.IsSplit);
        Assert.Equal(2, q4.PartCount);
        Assert.True(q4.Complete);
        Assert.Equal(150, q4.SizeBytes);
        Assert.Equal(2, q4.FilePaths.Count);
        ModelQuantChoice q8 = row.QuantChoices.Single(c => c.Quantization == "Q8_0");
        Assert.False(q8.IsSplit);
        Assert.Equal(300, q8.SizeBytes);
        // The raw file list keeps every .gguf, including the projector, for the existing callers.
        Assert.Equal(4, row.GgufFiles.Count);
    }

    [Fact]
    public async Task A_listed_split_set_with_a_part_missing_is_shown_as_an_incomplete_choice()
    {
        var handler = new ListingHandler(Listing(Repo("org/partial", downloads: 1, likes: 0,
            ("Q5_K_M/model-00001-of-00003.gguf", 100),
            ("Q5_K_M/model-00003-of-00003.gguf", 50))));
        var service = new ModelDownloadService(new HttpClient(handler));

        ModelSearchResult row = Assert.Single(await service.SearchAsync("partial", 15, CancellationToken.None));

        ModelQuantChoice choice = Assert.Single(row.QuantChoices);
        Assert.Equal("Q5_K_M", choice.Quantization);
        Assert.True(choice.IsSplit);
        Assert.Equal(3, choice.PartCount);
        Assert.False(choice.Complete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_hints_keep_exact_immutable_publisher_coordinates_without_inventing_a_revision(bool pins)
    {
        string sha = new('a', 40);
        var handler = new ListingHandler(Listing(new
        {
            id = "org/model", sha = pins ? sha : "main",
            siblings = new[]
            {
                new { rfilename = "first/shared-Q4_K_M.gguf", size = 100 },
                new { rfilename = "second/shared-Q4_K_M.gguf", size = 200 },
                new { rfilename = "parts/model-00001-of-00002.gguf", size = 300 },
                new { rfilename = "parts/mmproj-model.gguf", size = 25 },
                new { rfilename = "parts/../untrusted.gguf", size = 20 }
            }
        }));
        var service = new ModelDownloadService(new HttpClient(handler));
        ModelSearchResult row = Assert.Single(await service.SearchAsync("model", 1, CancellationToken.None));
        Assert.Equal(pins ? sha : null, row.RepositoryRevision);
        Assert.Equal(new[] { "first/shared-Q4_K_M.gguf", "second/shared-Q4_K_M.gguf" },
            row.GgufFiles.Select(f => f.RepositoryPath).OfType<string>());
    }

    private const long GiB = 1024L * 1024 * 1024;
    private static RuntimeManagerHardwareStatus FitFixture() => new()
    {
        GpuDetected = true, VramTotalMib = 16384, RamTotalBytes = 32 * GiB, GpuInventoryAvailable = true,
        GpuAdapters = [new() { Index = 0, Name = "Synthetic GPU", DedicatedVideoMemoryBytes = 16 * GiB }]
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Advisory_fit_uses_only_consistent_publisher_footprints(bool conflictSize, bool conflictHash)
    {
        string digest = new('a', 64);
        var handler = new ListingHandler(Listing(new
        {
            id = "org/model", sha = new string('b', 40),
            siblings = new object[]
            {
                new { rfilename = "weights/model-Q4_K_M.gguf", size = 4 * GiB,
                    lfs = new { size = (conflictSize ? 20 : 4) * GiB,
                        sha256 = digest, oid = conflictHash ? new string('c', 64) : "sha256:" + digest } },
                new { rfilename = "weights/model-Q3_K_M.gguf", size = 6 * GiB },
                new { rfilename = "extra/model.safetensors", size = 111, lfs = new { size = 222 } }
            }
        }));
        var service = new ModelDownloadService(new HttpClient(handler));
        ModelSearchResult row = Assert.Single(await service.SearchAsync("model", 1, CancellationToken.None));
        Assert.Single(handler.RequestUrls);
        Assert.Contains("blobs=true", handler.RequestUrls[0]);
        Assert.Equal(3, row.GgufFiles.Count);
        Assert.Equal(111, row.GgufFiles.Single(f => f.FileName == "model.safetensors").SizeBytes);

        bool conflicted = conflictSize || conflictHash;
        ModelQuantChoice preferred = row.QuantChoices.Single(c => c.Quantization == "Q4_K_M");
        Assert.All(preferred.PartSha256, item => Assert.Null(item));
        var hardware = FitFixture();
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint(row.QuantChoices,
            size => ModelDiscoverPolicy.FitFromEstimate(ModelHardwareFitEstimator.Estimate(size, hardware)));
        Assert.Equal(conflicted ? "Q3_K_M" : "Q4_K_M", choice?.Quantization);
        Assert.Equal(DiscoverFit.RunsFast, fit);
        Assert.Equal(conflicted ? 0 : 4 * GiB, preferred.SizeBytes);
        Assert.Equal(conflicted ? 0 : 4 * GiB, row.GgufFiles.Single(f => f.FileName == "model-Q4_K_M.gguf").SizeBytes);
        Assert.Equal("weights/model-Q4_K_M.gguf",
            row.GgufFiles.Single(f => f.FileName == "model-Q4_K_M.gguf").RepositoryPath);
    }

    [Theory]
    [InlineData("weights/model-Q4_K_M.gguf")]
    [InlineData("WEIGHTS/MODEL-Q4_K_M.gguf")]
    public async Task Nonunique_GGUF_path_never_enters_hardware_fit_but_remains_browseable(string alias)
    {
        var handler = new ListingHandler(Listing(Repo("org/model", 1, 0,
            ("weights/model-Q4_K_M.gguf", 4 * GiB), (alias, 20 * GiB))));
        var service = new ModelDownloadService(new HttpClient(handler));
        ModelSearchResult row = Assert.Single(await service.SearchAsync("model", 1, CancellationToken.None));
        Assert.Single(handler.RequestUrls);
        Assert.Equal(2, row.QuantChoices.Count);
        Assert.Equal(2, row.GgufFiles.Count);
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint(row.QuantChoices, _ => DiscoverFit.RunsFast);
        Assert.Null(choice);
        Assert.Equal(DiscoverFit.Unknown, fit);
        Assert.All(row.GgufFiles, file => Assert.Equal(0, file.SizeBytes));
    }

    [Fact]
    public async Task Disputed_shard_keeps_topology_but_its_subtotal_cannot_drive_fit()
    {
        var handler = new ListingHandler(Listing(new
        {
            id = "org/model",
            siblings = new object[]
            {
                new { rfilename = "Q4_K_M/model-00001-of-00002.gguf", size = 2 * GiB },
                new { rfilename = "Q4_K_M/model-00002-of-00002.gguf", size = 2 * GiB, lfs = new { size = 20 * GiB } },
                new { rfilename = "legacy/model-Q3_K_M.gguf", lfs = new { size = 6 * GiB } }
            }
        }));
        var service = new ModelDownloadService(new HttpClient(handler));
        ModelSearchResult row = Assert.Single(await service.SearchAsync("model", 1, CancellationToken.None));
        var split = Assert.Single(row.QuantChoices, choice => choice.IsSplit);
        Assert.True(split.Complete);
        Assert.Equal(2, split.PartCount);
        Assert.Equal(2, split.FilePaths.Count);
        Assert.Equal("Q3_K_M", ModelDiscoverPolicy.ChooseSearchFootprint(row.QuantChoices, _ => DiscoverFit.RunsFast).Choice?.Quantization);
        Assert.Equal(new long[] { 2 * GiB, 0 }, split.PartSizeBytes);
        Assert.Single(handler.RequestUrls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Existing_one_detail_hydration_applies_the_same_fit_rule_without_an_extra_request(bool disputed)
    {
        const string repo = "org/model";
        string revision = new('d', 40);
        var search = Listing(new { id = repo, siblings = new[] { new { rfilename = "model-Q4_K_M.gguf" } } });
        var detail = JsonSerializer.Serialize(new
        {
            id = repo, sha = revision,
            siblings = new[] { new { rfilename = "model-Q4_K_M.gguf", size = 4 * GiB,
                lfs = new { size = (disputed ? 20 : 4) * GiB } } }
        });
        var handler = new ListingHandler(search, detail);
        var service = new ModelDownloadService(new HttpClient(handler));
        ModelSearchResult row = Assert.Single(await service.SearchAsync("model", 1, CancellationToken.None));
        Assert.Equal(2, handler.RequestUrls.Count);
        Assert.Contains("/api/models?search=", handler.RequestUrls[0]);
        Assert.EndsWith("/api/models/org/model?blobs=true", handler.RequestUrls[1]);
        Assert.Equal(revision, row.RepositoryRevision);
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint(row.QuantChoices, _ => DiscoverFit.RunsFast);
        Assert.Equal(disputed ? DiscoverFit.Unknown : DiscoverFit.RunsFast, fit);
        Assert.Equal(disputed ? null : "Q4_K_M", choice?.Quantization);
        Assert.Single(row.GgufFiles);
    }

    private static string Listing(params object[] repos) => JsonSerializer.Serialize(repos);

    private static object Repo(string id, int downloads, int likes, params (string Path, long Size)[] files) => new
    {
        id,
        downloads,
        likes,
        tags = Array.Empty<string>(),
        siblings = files.Select(f => new { rfilename = f.Path, size = f.Size }).ToArray()
    };

    private sealed class ListingHandler(string json, string? detail = null) : HttpMessageHandler
    {
        public string? LastUrl { get; private set; }
        public List<string> RequestUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri?.ToString();
            RequestUrls.Add(LastUrl!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(detail is not null && request.RequestUri?.AbsolutePath == "/api/models/org/model"
                    ? detail : json, Encoding.UTF8, "application/json")
            });
        }
    }
}
