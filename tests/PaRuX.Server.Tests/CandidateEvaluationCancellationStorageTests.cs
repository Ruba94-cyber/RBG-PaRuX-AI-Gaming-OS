using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvaluationCancellationStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-job-cancel-").FullName;
    private DateTime _now = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_cancel_is_signaled_when_pruning_cannot_write_candidate_history(bool failureAlreadyObserved)
    {
        string state = Directory.CreateDirectory(Path.Combine(_root, "state")).FullName;
        string models = Directory.CreateDirectory(Path.Combine(_root, "models")).FullName;
        string oldHistoryPath = Path.Combine(state, CandidateEvaluationJobStore.FileName);
        var candidate = CreateInertCandidate(state, models);
        var catalog = new ModelDiscoveryCatalogStore(state);
        var store = new CandidateEvaluationJobStore(state);
        var evidence = new CandidateEvidenceService(catalog, new CandidateEvidenceStore(state), models, () => _now);
        var quality = new QualityRunner();
        using var jobs = new CandidateEvaluationJobService(catalog, evidence, quality, new NoPerformanceRunner(),
            default, () => false, () => _now, store);

        var seed = jobs.TryStart(candidate.Key, "fixture.gguf", default);
        Assert.Equal("Accepted", seed.Outcome);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (jobs.Get(seed.JobId!)?.CompletedUtc is null) await Task.Delay(10, timeout.Token);
        Assert.Equal("Failed", jobs.Get(seed.JobId!)?.Status); // terminal row that can later expire

        var active = jobs.TryStart(candidate.Key, "fixture.gguf", default);
        Assert.Equal("Accepted", active.Outcome);
        await quality.Active.Task.WaitAsync(timeout.Token);
        string original = File.ReadAllText(oldHistoryPath);
        File.Move(oldHistoryPath, oldHistoryPath + ".preserved");
        Directory.CreateDirectory(oldHistoryPath); // legitimate local publication I/O collision
        _now = _now.AddDays(8);

        if (failureAlreadyObserved)
        {
            Assert.Throws<InvalidDataException>(() => jobs.List());
            Assert.Throws<InvalidDataException>(() => jobs.Cancel(seed.JobId!)); // wrong job cannot stop the runner
            Assert.False(quality.Stopped.Task.IsCompleted);
        }

        Assert.Throws<InvalidDataException>(() => jobs.Cancel(active.JobId!));
        await quality.Stopped.Task.WaitAsync(timeout.Token);
        await jobs.StopAsync(timeout.Token);

        Assert.Throws<InvalidDataException>(() => jobs.Get(active.JobId!));
        Assert.Equal(original, File.ReadAllText(oldHistoryPath + ".preserved"));
        Assert.Empty(Directory.EnumerateFiles(state, "*.tmp"));
    }

    private ModelDiscoveryCandidate CreateInertCandidate(string state, string models)
    {
        string revision = new('a', 40);
        const string repo = "fixture/model", name = "fixture.gguf", path = "weights/" + name;
        byte[] data = Encoding.UTF8.GetBytes("inert candidate fixture");
        File.WriteAllBytes(Path.Combine(models, name), data);
        var candidate = new ModelDiscoveryCandidate
        {
            Provider = ModelDiscoveryIdentity.Provider,
            ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion,
            RepoId = repo, Revision = revision, RepoFilePath = path,
            Key = ModelDiscoveryIdentity.Key(repo, revision, path),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, path),
            DeclaredLicense = "MIT", FirstSeenUtc = _now, LastSeenUtc = _now
        };
        new ModelDiscoveryCatalogStore(state).Save(new ModelDiscoveryCatalog { Candidates = [candidate] });
        ModelDownloadProvenanceManifestStore.Upsert(models, name, new ModelDownloadProvenance
        {
            RepoId = repo, Revision = revision, ModelCardUrl = "https://huggingface.co/" + repo + "/tree/" + revision,
            RepoFilePath = path, PinnedSourceUrl = candidate.PinnedUrl, LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared,
            PublisherDeclaredLicense = "MIT", MetadataObservedUtc = _now.AddSeconds(-1),
            ComputedSha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
            IntegrityStatus = "unavailable", SizeBytes = data.Length, FileLastWriteUtc = _now, CompletedUtc = _now
        });
        return candidate;
    }

    private sealed class QualityRunner : ICandidateTextQualityRunner
    {
        private int _calls;
        internal readonly TaskCompletionSource Active = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CandidateTextQualityRunResult> RunAsync(string key, string file, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1) return new("Failed", false, null);
            Active.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { Stopped.SetResult(); throw; }
            throw new InvalidOperationException("The inert runner must not finish without cancellation.");
        }
    }

    private sealed class NoPerformanceRunner : ICandidateTextPerformanceRunner
    {
        public Task<CandidateTextPerformanceRunResult> RunAsync(string key, string file, CancellationToken ct) =>
            throw new InvalidOperationException("No performance runner should be invoked.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
