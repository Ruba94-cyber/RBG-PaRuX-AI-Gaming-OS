using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryFileBudgetTests
{
    private const long Gib = 1024L * 1024 * 1024;
    private const string PinnedPath = "z-image-reviewed-bf16.safetensors";
    private static readonly string Sha = new('b', 64);
    private static readonly string Revision = new('a', 40);

    [Fact]
    public void Larger_hashless_files_do_not_hide_a_publisher_pinned_media_candidate()
    {
        var files = Enumerable.Range(1, 8).Select(i => new MediaRepoFile(
            $"z-image-observation-{i}-bf16.safetensors", (long)(4 + i) * Gib,
            i == 8 ? new string('n', 64) : null)).Append(new(PinnedPath, 2 * Gib, Sha));
        var selected = MediaDiscoveryPolicy.SelectCheckpointFiles(files, out string? refusal);
        Assert.Null(refusal);
        Assert.Equal(MediaDiscoveryPolicy.MaxFilesPerRepo, selected.Count);
        Assert.Equal(PinnedPath, selected[0].Path);
        Assert.Equal(12 * Gib, selected[1].SizeBytes);
        Assert.Equal(8 * Gib, selected[^1].SizeBytes);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    public void A_smaller_pinned_variant_keeps_a_place_in_the_candidate_budget(int smallGib)
    {
        var smallest = new MediaRepoFile(PinnedPath, smallGib * Gib, Sha);
        var files = Enumerable.Range(10, 7).Select(size => new MediaRepoFile(
                $"z-image-{size}-fp16.safetensors", size * Gib, VariantSha(size)))
            .Append(smallest).Append(new("z-image-unverified-fp8.safetensors", Gib, null));
        var picked = MediaDiscoveryPolicy.SelectCheckpointFiles(files, out string? refusal);
        Assert.Null(refusal);
        Assert.Equal(MediaDiscoveryPolicy.MaxFilesPerRepo, picked.Count);
        Assert.Equal(new[] { 16 * Gib, 15 * Gib, 14 * Gib, smallGib * Gib },
            picked.Take(MediaDiscoveryPolicy.MaxCandidatesPerRepo).Select(file => file.SizeBytes));
        Assert.Single(picked, f => f == smallest);
        Assert.DoesNotContain(picked, f => f.Sha256 is null);
    }

    [Fact]
    public void Moving_a_selected_lighter_variant_does_not_duplicate_it_or_add_an_inspection()
    {
        var files = Enumerable.Range(6, 6).Select(size => new MediaRepoFile(
            $"z-image-{size}-fp16.safetensors", size * Gib, VariantSha(size))).ToArray();
        var picked = MediaDiscoveryPolicy.SelectCheckpointFiles(files, out _);
        Assert.Equal(new[] { 11 * Gib, 10 * Gib, 9 * Gib, 6 * Gib, 8 * Gib, 7 * Gib },
            picked.Select(file => file.SizeBytes));
        Assert.Equal(files.Length, picked.Distinct().Count());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 3)]
    public async Task Live_discovery_preserves_reviewed_identity_when_a_repository_exceeds_its_file_budget(
        bool allPinned, int inspectedAt)
    {
        string root = Path.Combine(Path.GetTempPath(), "media-file-budget-" + Guid.NewGuid().ToString("N"));
        using var network = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(Path.Combine(root, "internet"));
        internet.SetEnabled(true);
        var provider = new Provider(allPinned);
        var service = new MediaDiscoveryService(provider, new MediaDiscoveryStore(root),
            MediaCompanionRegistry.Shipped, internetSettings: internet);
        try
        {
            var result = await service.SearchLiveDetailedAsync("z image", default);
            var candidate = Assert.Single(result.Candidates, c => c.Path == PinnedPath);
            Assert.Equal(Revision, candidate.Revision);
            Assert.Equal(Sha, candidate.Sha256);
            Assert.Equal(2 * Gib, candidate.SizeBytes);
            Assert.Equal("image.generate", candidate.Capability);
            Assert.Equal("standard", candidate.Lane);
            Assert.Equal("apache-2.0", candidate.License);
            Assert.Equal(PinnedPath, provider.Inspected[inspectedAt]);
            Assert.Equal(MediaDiscoveryPolicy.MaxCandidatesPerRepo, provider.Inspected.Count);
            Assert.Equal(!allPinned, result.Candidates.Any(c => c.Sha256 is null)); // observation-only rows still surface
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string VariantSha(int i) => i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class Provider(bool allPinned) : IMediaDiscoveryProvider
    {
        public List<string> Inspected { get; } = [];

        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? etag, CancellationToken ct) =>
            Task.FromResult(new MediaSearchPage(false, null, [new MediaRepoSummary
            {
                Id = "fixture/z-image", Sha = Revision, License = "apache-2.0", Gated = "false",
                PipelineTag = "text-to-image"
            }]));

        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MediaRepoFile>>(Enumerable.Range(1, 8)
                .Select(i => new MediaRepoFile($"z-image-observation-{i}-bf16.safetensors", (long)(4 + i) * Gib,
                    allPinned ? VariantSha(i) : null))
                .Append(new(PinnedPath, 2 * Gib, Sha)).ToArray());

        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            Task.FromResult<string?>("Synthetic discovery fixture.");

        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct)
        {
            Inspected.Add(path);
            string[] names = ["noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w", "layers.0.w"];
            return Task.FromResult(new SafetensorsHeader(500, fileBytes,
                names.Select((name, i) => new SafetensorsTensor(name, "BF16", [1], i * 2, i * 2 + 2)).ToArray(),
                new Dictionary<string, string>()));
        }
    }
}
