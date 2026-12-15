using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryRefreshClockTests
{
    private static readonly DateTime Now = new(2026, 8, 3, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, 60, 360)]
    [InlineData(false, 60, 360)]
    [InlineData(false, -15, 720)]
    [InlineData(false, -15, null)]
    public async Task Future_attempts_and_incoherent_schedule_do_not_suppress_refresh(
        bool force, int attemptOffsetMinutes, int? scheduleOffsetMinutes)
    {
        using var rig = new Rig(attemptOffsetMinutes, scheduleOffsetMinutes, null);
        var refresh = await rig.Service.RefreshAsync(force, default);
        Assert.Equal("ok", refresh.Outcome);
        Assert.True(rig.Provider.Calls > 0);
        Assert.Equal(Now, rig.Store.Load().LastAttemptUtc);
        Assert.Equal(Now + MediaDiscoveryService.SuccessCooldown, rig.Store.Load().NextRefreshUtc);
    }

    [Theory]
    [InlineData(false, -15, 360, null)]
    [InlineData(false, -5, 15, "offline")]
    [InlineData(true, 0, 360, null)]
    public async Task Coherent_intervals_still_prevent_requery(bool force, int offset, int cooldown, string? error)
    {
        using var rig = new Rig(offset, cooldown, error);
        var refresh = await rig.Service.RefreshAsync(force, default);
        Assert.Equal("cooldown", refresh.Outcome);
        Assert.Equal(0, rig.Provider.Calls);
        Assert.Equal(Now.AddMinutes(offset), rig.Store.Load().LastAttemptUtc);
    }

    [Theory]
    [InlineData(60, true, 1)]
    [InlineData(-60, true, 0)]
    [InlineData(-60, false, 1)]
    public async Task Only_a_currently_matching_past_inspection_can_be_reused(int offset, bool hasPipeline, int inspections)
    {
        using var rig = new Rig(-60, null, null);
        rig.Provider.OfferRepo = true;
        var catalogue = rig.Store.Load();
        catalogue.Inspected.Add(new MediaInspectedRepo
        {
            RepoId = "fixture/image",
            Revision = EmptyProvider.Revision,
            PipelineTag = hasPipeline ? "text-to-image" : null,
            PublisherDeclaredPipeline = hasPipeline,
            InspectedUtc = Now.AddMinutes(offset),
            Outcome = "rejected:no_safetensors_file"
        });
        rig.Store.Save(catalogue);

        var refresh = await rig.Service.RefreshAsync(true, default);

        Assert.Equal("ok", refresh.Outcome);
        Assert.Equal(inspections, rig.Provider.ListCalls);
        Assert.Equal(inspections, refresh.RepositoriesInspected);
        Assert.Equal(inspections == 0 ? Now.AddMinutes(offset) : Now,
            Assert.Single(rig.Store.Load().Inspected).InspectedUtc);
    }

    private sealed class Rig : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "media-clock-" + Guid.NewGuid().ToString("N"));
        private readonly IDisposable _network = ModelNetworkPolicy.OverrideForTests(false);
        public MediaDiscoveryStore Store { get; }
        public EmptyProvider Provider { get; } = new();
        public MediaDiscoveryService Service { get; }

        public Rig(int attemptOffsetMinutes, int? scheduleOffsetMinutes, string? error)
        {
            Store = new MediaDiscoveryStore(_root);
            DateTime attempted = Now.AddMinutes(attemptOffsetMinutes);
            Store.Save(new MediaDiscoveryCatalog
            {
                AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion,
                LastAttemptUtc = attempted,
                LastSuccessUtc = error is null ? attempted : attempted.AddHours(-1),
                NextRefreshUtc = scheduleOffsetMinutes is int offset ? attempted.AddMinutes(offset) : null,
                LastErrorCode = error
            });
            Service = new MediaDiscoveryService(Provider, Store, MediaCompanionRegistry.Shipped,
                utcNow: () => Now, pause: (_, _) => Task.CompletedTask);
        }
        public void Dispose()
        {
            _network.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class EmptyProvider : IMediaDiscoveryProvider
    {
        public static readonly string Revision = new('a', 40);
        public bool OfferRepo { get; set; }
        public int Calls { get; private set; }
        public int ListCalls { get; private set; }
        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new MediaSearchPage(false, null,
                OfferRepo && query.PipelineTag == "text-to-image"
                    ? [new MediaRepoSummary
                    {
                        Id = "fixture/image", Sha = Revision, License = "mit", Gated = "false", PipelineTag = "text-to-image"
                    }]
                    : []));
        }
        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<MediaRepoFile>>([]);
        }
        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path, long fileBytes, CancellationToken ct)
            => throw new InvalidOperationException();
    }
}
