using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoveredTransferAdmissionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("discovered-transfer-admission").FullName;

    [Theory]
    [InlineData("active", true)]
    [InlineData("ignore", false)]
    [InlineData("different observation", false)]
    [InlineData("different pin", false)]
    public async Task Fresh_transfer_queues_only_under_the_exact_still_active_local_review(string state, bool accepted)
    {
        var stamp = new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc);
        var now = stamp.AddMinutes(2);
        var store = new ModelDiscoveryCatalogStore(_root);
        var discovery = new ModelDiscoveryService(new NoNetwork(), store, () => now);
        var reviewed = new ModelDiscoveryCandidate
        {
            RepoId = "fixture/standard",
            RepoFilePath = "chat-Q4_K_M.gguf",
            Revision = new string('b', 40),
            PublicUngatedVerified = true,
            DeclaredSizeBytes = 100,
            DeclaredSha256 = new string('a', 64),
            DeclaredLicense = "mit",
            FirstSeenUtc = stamp,
            LastSeenUtc = stamp,
        };
        reviewed.Key = ModelDiscoveryIdentity.Key(reviewed.RepoId, reviewed.Revision, reviewed.RepoFilePath);
        reviewed.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(reviewed.RepoId, reviewed.Revision, reviewed.RepoFilePath);
        var catalog = new ModelDiscoveryCatalog { LastSuccessUtc = stamp, Candidates = [reviewed] };
        store.Save(catalog);

        // These commits happen after capturing the review, while HEAD/budget
        // checks are still pending. Final enqueue needs the exact settled row.
        if (state == "ignore") Assert.True(await discovery.IgnoreAsync(reviewed.Key, default));
        if (state is "different observation" or "different pin")
        {
            catalog = store.Load();
            var changed = Assert.Single(catalog.Candidates);
            if (state == "different observation")
                catalog.LastSuccessUtc = changed.LastSeenUtc = now;
            else
                changed.DeclaredSha256 = new string('c', 64);
            store.Save(catalog);
        }

        int calls = 0;
        bool Enqueue() { calls++; return true; }
        if (accepted)
            Assert.True(discovery.AdmitFreshDownload(reviewed, stamp, Enqueue));
        else
            Assert.Throws<InvalidDataException>(() => discovery.AdmitFreshDownload(reviewed, stamp, Enqueue));
        Assert.Equal(accepted ? 1 : 0, calls);
    }

    [Fact]
    public void The_final_catalog_gate_is_only_used_for_fresh_discovered_transfers()
    {
        const string relative = "src/PaRuX.Server/ModelDownloadService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("internal Task<ModelDownloadStatus> CreateDiscoveredCandidateDownloadAsync", StringComparison.Ordinal);
        int gate = source.IndexOf("admitFreshDiscoveredTransfer: enqueue => discovery.AdmitFreshDownload", begin, StringComparison.Ordinal);
        Assert.True(gate > begin);
        int existing = source.IndexOf("return existingStatus;", begin, StringComparison.Ordinal);
        int beforeNew = source.IndexOf("await verifyNewDiscoveredTransfer(ct)", begin, StringComparison.Ordinal);
        int passed = source.IndexOf("admitFreshDiscoveredTransfer: admitFreshDiscoveredTransfer", begin, StringComparison.Ordinal);
        Assert.True(passed > beforeNew);
        int head = source.IndexOf("Task<HttpResponseMessage> SendHead()", passed, StringComparison.Ordinal);
        int final = source.IndexOf("if (admitFreshDiscoveredTransfer(Enqueue))", head, StringComparison.Ordinal);
        Assert.True(begin < gate && gate < existing && existing < beforeNew && beforeNew < passed && passed < head && head < final);
        string admission = source[final..source.IndexOf("return Snapshot(entry);", final, StringComparison.Ordinal)];
        Assert.Contains("_ = Task.Run(() => DispatchDownloadAsync(entry, request));", admission);
        Assert.Contains("else _ = officialAdmission is null ? Enqueue() : officialAdmission.Start(Enqueue);", admission);
    }

    private sealed class NoNetwork : IModelDiscoveryProvider
    {
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No provider request is needed for final local admission.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
