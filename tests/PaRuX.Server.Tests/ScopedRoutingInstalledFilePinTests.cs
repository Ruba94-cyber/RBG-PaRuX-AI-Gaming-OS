using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ScopedRoutingInstalledFilePinTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-scoped-file-pin-");
    private const string FileName = "chat-weights.gguf";
    private const string Repo = "fixture-org/text-model";
    private static readonly string Revision = new('a', 40);
    private static readonly string Key = ModelDiscoveryIdentity.Key(Repo, Revision, FileName);
    private static readonly ScopedRoutingFilePin Pin = new(new string('f', 64), 100);

    [Theory]
    [InlineData(ScopedRouteMode.Force)]
    [InlineData(ScopedRouteMode.Prefer)]
    public void The_server_pin_survives_reload_and_is_carried_only_by_the_scoped_route(string mode)
    {
        string state = _fixture.FullName;
        CapabilityRoutingPreferenceStore.Set("standard", "balanced", Request(mode), state, Pin);
        File.Delete(Path.Combine(state, "capability-routing-overrides.json"));
        var resolved = Assert.IsType<ScopedRoutingOverrideDto>(CapabilityRoutingPreferenceStore.Get("standard", "balanced", state));
        Assert.Equal(Pin, resolved.InstalledFilePin);
        Assert.Equal(Pin, BuildRoute(resolved).ScopedInstalledFilePin);
        Assert.Null(ChatProxyService.BuildRouteRequest(new ChatRoutingPreferenceStore.Preference
        {
            Mode = RouteMode.Manual, ManualModelFileName = "other.gguf"
        }, null, "Explain this", resolved).ScopedInstalledFilePin);
        Assert.Null(JsonSerializer.Deserialize<RouteRequest>(JsonSerializer.Serialize(BuildRoute(resolved)))!.ScopedInstalledFilePin);
    }

    [Theory]
    [InlineData(ScopedRouteMode.Force, "", 100)]
    [InlineData(ScopedRouteMode.Prefer, null, 100)]
    [InlineData(ScopedRouteMode.Force, "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", 0)]
    public void Malformed_pins_do_not_replace_an_existing_selection(string mode, string? digest, long bytes)
    {
        string state = _fixture.FullName;
        CapabilityRoutingPreferenceStore.Set("standard", "balanced", Request(mode), state, Pin);
        Assert.Throws<InvalidDataException>(() =>
            CapabilityRoutingPreferenceStore.Set("standard", "balanced", Request(mode), state, new(digest!, bytes)));
        Assert.Equal(Pin, CapabilityRoutingPreferenceStore.Get("standard", "balanced", state)!.InstalledFilePin);
    }

    [Fact]
    public void A_legacy_choice_remains_readable_without_inventing_a_pin()
    {
        string state = _fixture.FullName;
        CapabilityRoutingPreferenceStore.Set("standard", "balanced", Request(ScopedRouteMode.Force), state);
        Assert.Null(CapabilityRoutingPreferenceStore.Get("standard", "balanced", state)!.InstalledFilePin);
        Assert.Throws<InvalidDataException>(() => CapabilityRoutingPreferenceStore.Set("standard", "balanced",
            new() { Mode = ScopedRouteMode.Automatic }, state, Pin));
    }

    [Theory]
    [InlineData(ScopedRouteMode.Force, true, false)]
    [InlineData(ScopedRouteMode.Force, false, true)]
    [InlineData(ScopedRouteMode.Prefer, true, false)]
    [InlineData(ScopedRouteMode.Prefer, false, true)]
    [InlineData(ScopedRouteMode.Force, false, false)]
    [InlineData(ScopedRouteMode.Prefer, false, false)]
    public async Task Reissued_bytes_at_the_same_publisher_location_require_a_new_selection(
        string mode, bool changeDigest, bool changeSize)
    {
        string state = _fixture.CreateSubdirectory("state").FullName;
        string models = _fixture.CreateSubdirectory("models").FullName;
        string runtime = _fixture.CreateSubdirectory("local-runtime").FullName;
        using var root = LocalAiPaths.UseRootForTests(runtime);
        using var library = ModelDownloadService.UseModelsDirectoryForTests(models);
        Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.GameMarkerFile)!);
        // Keep the existing launch gate closed even on fixture errors and previous implementations.
        File.WriteAllText(LocalAiPaths.GameMarkerFile, "gaming-test-fixture");

        const string license = "MIT";
        var catalog = new ModelDiscoveryCatalogStore(state);
        catalog.Save(new ModelDiscoveryCatalog { Candidates =
        [
            new()
            {
                Provider = ModelDiscoveryIdentity.Provider, ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion,
                Key = Key, RepoId = Repo, RepoFilePath = FileName, Revision = Revision,
                PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(Repo, Revision, FileName), DeclaredLicense = license,
                FirstSeenUtc = DateTime.UtcNow, LastSeenUtc = DateTime.UtcNow
            }
        ] });
        byte[] content = "synthetic weight bytes"u8.ToArray();
        string file = Path.Combine(models, FileName);
        async Task PublishFixtureAsync(byte[] bytes)
        {
            await File.WriteAllBytesAsync(file, bytes);
            ModelDownloadProvenanceManifestStore.Upsert(models, FileName, new()
            {
                RepoId = Repo, RepoFilePath = FileName, Revision = Revision,
                ModelCardUrl = "https://huggingface.co/" + Repo + "/tree/" + Revision,
                PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(Repo, Revision, FileName),
                LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = license,
                MetadataObservedUtc = DateTime.UtcNow.AddMinutes(-1),
                ComputedSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                IntegrityStatus = "unavailable", SizeBytes = bytes.Length, CompletedUtc = DateTime.UtcNow,
                FileLastWriteUtc = File.GetLastWriteTimeUtc(file)
            });
        }

        await PublishFixtureAsync(content);
        var evidence = new CandidateEvidenceService(catalog, new CandidateEvidenceStore(state), models);
        ScopedRoutingOverrideDto stored;
        using (var observed = await evidence.TryCaptureSnapshotReadLeaseAsync(Key, FileName, CancellationToken.None))
        {
            var identity = Assert.IsType<CandidateEvidenceIdentity>(observed?.Identity);
            stored = CapabilityRoutingPreferenceStore.Set("standard", "balanced", Request(mode), state,
                new(identity.LocalSha256, identity.SizeBytes));
        }
        if (changeDigest || changeSize)
        {
            byte[] updated = changeSize ? [.. content, (byte)'!'] : (byte[])content.Clone();
            if (changeDigest) updated[0] = (byte)'S';
            await PublishFixtureAsync(updated);
            using var reissued = await evidence.TryCaptureSnapshotReadLeaseAsync(Key, FileName, CancellationToken.None);
            var identity = Assert.IsType<CandidateEvidenceIdentity>(reissued?.Identity);
            Assert.Equal(Key, identity.CandidateKey);
            Assert.Equal(Revision, identity.Revision);
            Assert.Equal(FileName, identity.ManagedFileName);
            Assert.False(stored.InstalledFilePin!.Matches(identity));
        }

        var process = new LocalAiProcessManager();
        var router = new SmartRouterService(new RuntimeManagerService(process),
            new ModelBenchmarkService(new ModelBenchmarkStore(state), new NeverRunBenchmark()),
            new PaRuX.Server.CapabilityProfiler.CapabilityProfilerStore(state), evidence) { CapabilityModeRoot = state };
        RouteDecisionDto result = await router.ResolveAsync(BuildRoute(stored), CancellationToken.None);
        Assert.False(result.Success);
        Assert.False(result.Swapped);
        Assert.False(result.FellBackToStandard);
        Assert.Null(result.PreferenceFallbackReason);
        Assert.Null(result.ModelPath);
        Assert.Equal(mode, result.EffectiveOverrideMode);
        if (changeDigest || changeSize)
            Assert.Equal(SmartRouterService.ScopedInstalledFileChangedMessage, result.Message);
        else
            Assert.Contains("Gaming hard-off", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static RouteRequest BuildRoute(ScopedRoutingOverrideDto row) =>
        ChatProxyService.BuildRouteRequest(new ChatRoutingPreferenceStore.Preference
            { Mode = RouteMode.Auto, AutoProfile = AutoIntelligenceProfile.Balanced },
            null, "Hello", row);

    private static SetScopedRoutingOverrideRequest Request(string mode) =>
        new() { Mode = mode, CandidateKey = Key, Revision = Revision, ManagedFileName = FileName };

    private sealed class NeverRunBenchmark : IModelBenchmarkRunner
    {
        public Task<ModelBenchmarkMeasurement> RunAsync(string modelPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The benchmark must not run.");
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
