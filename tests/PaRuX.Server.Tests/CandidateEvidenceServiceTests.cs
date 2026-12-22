using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvidenceServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Revision = new('a', 40);
    private static readonly string SuiteHash = CandidateTextQualitySuite.Sha256;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-candidate-evidence", Guid.NewGuid().ToString("N"));
    private readonly string _models;
    private readonly string _state;
    private readonly ModelDiscoveryCandidate _candidate;
    private readonly ModelDiscoveryCatalogStore _catalog;
    private readonly CandidateEvidenceStore _store;
    private readonly CandidateEvidenceService _service;
    private DateTime _observationClock = Now;
    private Func<DateTime>? _readObservationClock;
    private long _routingRevision;

    public CandidateEvidenceServiceTests()
    {
        _models = Path.Combine(_root, "models");
        _state = Path.Combine(_root, "state");
        Directory.CreateDirectory(_models);
        _candidate = new ModelDiscoveryCandidate
        {
            Provider = ModelDiscoveryIdentity.Provider,
            ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion,
            RepoId = "org/model", Revision = Revision, RepoFilePath = "weights/model.gguf",
            Key = ModelDiscoveryIdentity.Key("org/model", Revision, "weights/model.gguf"),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl("org/model", Revision, "weights/model.gguf"),
            DeclaredLicense = "MIT",
            FirstSeenUtc = Now, LastSeenUtc = Now
        };
        _catalog = new ModelDiscoveryCatalogStore(_state);
        _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { _candidate } });
        _store = new CandidateEvidenceStore(_state);
        _service = new CandidateEvidenceService(_catalog, _store, _models,
            () => _readObservationClock?.Invoke() ?? _observationClock, () => _routingRevision);
        File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-1");
        WriteProvenance();
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("mobile")]
    [InlineData("provider")]
    [InlineData("desktop-through-tunnel")]
    [InlineData("desktop-nonloopback")]
    public async Task Cold_history_refuses_non_desktop_callers_before_opening_any_history(string owner)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Connection.RemoteIpAddress = owner == "desktop-nonloopback" ? System.Net.IPAddress.Parse("192.0.2.1")
            : System.Net.IPAddress.Loopback;
        if (owner.StartsWith("desktop", StringComparison.Ordinal)) context.Items["PaRuXOwner"] = "desktop";
        else if (owner != "anonymous") context.Items["PaRuXOwner"] = owner;
        if (owner == "desktop-through-tunnel") context.Items[PaRuX.Server.Tunnel.TunnelBoundaryMiddleware.ItemKey] = true;
        var result = await CandidateColdDiagnosticWire.ReadHistoryAsync(_candidate.Key, default,
            null!, null!, null!, context, default);
        Assert.Equal(403, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("matched", "retained_receipt")]
    [InlineData("latest-terminal-negative", "retained_receipt")]
    [InlineData("wrong-file-current-pin", "reviewed_file_changed")]
    [InlineData("changed-weight-same-length", "reviewed_file_changed")]
    [InlineData("different-historical-identity", "no_retained_receipt")]
    [InlineData("ambiguous-clock", "history_unavailable")]
    [InlineData("contradictory-terminal", "history_unavailable")]
    [InlineData("future-history", "history_unavailable")]
    [InlineData("corrupt-history", "history_unavailable")]
    [InlineData("disabled", "diagnostic_unavailable")]
    [InlineData("retired-at-publication", "diagnostic_unavailable")]
    [InlineData("none", "no_retained_receipt")]
    [InlineData("purged-store", "no_retained_receipt")]
    [InlineData("tombstoned-candidate", "reviewed_file_changed")]
    [InlineData("new-verified-digest", "no_retained_receipt")]
    public async Task Cold_history_recovers_one_retained_receipt_without_resuming_or_changing_stores(
        string scenario, string expected)
    {
        const string model = "model.gguf";
        var exact = Assert.IsType<CandidateEvidenceIdentity>(await _service.TryCaptureSnapshotAsync(_candidate.Key, model, default));
        ModelDiscoveryCatalog catalog = _catalog.Load();
        catalog.Candidates.Single().DeclaredSha256 = exact.LocalSha256;
        catalog.Candidates.Single().DeclaredSizeBytes = exact.SizeBytes;
        _catalog.Save(catalog);

        var provenance = ModelDownloadProvenanceManifestStore.Get(_models, model)!;
        provenance.ExpectedSha256 = exact.LocalSha256;
        provenance.IntegrityStatus = "verified";
        provenance.FileLastWriteUtc = File.GetLastWriteTimeUtc(Path.Combine(_models, model));
        ModelDownloadProvenanceManifestStore.Upsert(_models, model, provenance);

        var store = new CandidateColdReceiptStore(_state);
        CandidateColdReceipt Receipt(CandidateEvidenceIdentity identity, DateTime at, string status = "Completed")
        {
            CandidatePerformanceEvidence evidence = Performance(identity);
            foreach (var sample in evidence.Samples)
            {
                sample.CachedPromptTokens = 0;
                sample.WholePromptTokens = sample.PromptTokens;
            }
            var recipe = CandidateColdPerformanceRecipe.V1;
            return new(Guid.NewGuid(), at, recipe.Sha256, identity,
                status == "Completed" ? recipe.BindEnvironment(evidence.Environment!) : null,
                status, null, status == "Completed" ? evidence.Samples : []);
        }
        void Add(CandidateColdReceipt receipt) =>
            Assert.True(store.TryAdd(receipt, () => true,
                receipt.Status == "Completed" ? new CandidateColdPublicationGate() : null));

        if (scenario == "different-historical-identity")
        {
            var different = JsonSerializer.Deserialize<CandidateEvidenceIdentity>(JsonSerializer.SerializeToUtf8Bytes(exact))!;
            different.LocalSha256 = new('c', 64);
            Add(Receipt(different, Now.AddSeconds(-1)));
        }
        else if (scenario == "future-history") Add(Receipt(exact, Now.AddSeconds(1)));
        else if (scenario != "none") Add(Receipt(exact, Now.AddSeconds(-2)));

        if (scenario == "latest-terminal-negative") Add(Receipt(exact, Now.AddSeconds(-1), "Cancelled"));
        if (scenario == "contradictory-terminal")
            Add(Receipt(exact, Now.AddSeconds(-1)) with { FailureReason = "internal_error" });
        if (scenario == "ambiguous-clock") Add(Receipt(exact, Now.AddSeconds(-2), "Failed"));
        string database = Path.Combine(_state, CandidateColdReceiptStore.FileName);
        if (scenario == "corrupt-history") File.WriteAllText(database, "{invalid");
        if (scenario == "changed-weight-same-length")
        {
            string file = Path.Combine(_models, model);
            DateTime stamp = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "payload-2");
            File.SetLastWriteTimeUtc(file, stamp);
        }
        if (scenario == "purged-store") File.Delete(database);
        if (scenario == "tombstoned-candidate")
        {
            catalog.Candidates.Single().Disposition = "ignored";
            catalog.Candidates.Single().IgnoredUtc = Now;
            _catalog.Save(catalog);
        }
        string currentlyReviewedSha = exact.LocalSha256;
        if (scenario == "new-verified-digest")
        {
            string file = Path.Combine(_models, model);
            byte[] replacement = Encoding.UTF8.GetBytes("payload-3");
            File.WriteAllBytes(file, replacement);
            currentlyReviewedSha = Convert.ToHexString(SHA256.HashData(replacement)).ToLowerInvariant();
            catalog.Candidates.Single().DeclaredSha256 = currentlyReviewedSha;
            provenance.ExpectedSha256 = provenance.ComputedSha256 = currentlyReviewedSha;
            provenance.FileLastWriteUtc = File.GetLastWriteTimeUtc(file);
            _catalog.Save(catalog);
            ModelDownloadProvenanceManifestStore.Upsert(_models, model, provenance);
        }
        byte[]? before = File.Exists(database) ? File.ReadAllBytes(database) : null;
        var request = new CandidateColdHistoryRequest(model, new(exact.Revision,
            scenario == "wrong-file-current-pin" ? new('d', 64) : currentlyReviewedSha, exact.SizeBytes));
        int observations = 0;
        bool Scope() => scenario != "disabled" && (++observations < 4 || scenario != "retired-at-publication");

        // Fresh service/store instances model reopening the owner review after a Core restart;
        // no live job ID or route ownership data is supplied by the caller.
        var reopened = new CandidateEvidenceService(_catalog, _store, _models, () => Now, () => _routingRevision);
        CandidateColdHistoryResponse result = await reopened.ReadColdHistoryAsync(exact.CandidateKey, request,
            new CandidateColdReceiptStore(_state), Scope, default);
        Assert.Equal(expected, result.Outcome);
        if (expected == "retained_receipt")
        {
            var observation = Assert.IsType<CandidateColdHistoryObservation>(result.Observation);
            Assert.Equal(exact.CandidateKey, observation.CandidateKey);
            Assert.Equal(request.Pin, observation.Pin);
            Assert.Equal(scenario == "latest-terminal-negative" ? "NotCompleted" : "ColdObserved", observation.CacheOutcome);
            Assert.Equal(scenario == "latest-terminal-negative" ? "Cancelled" : "Completed", observation.TerminalStatus);
            var wire = JsonSerializer.SerializeToElement(observation, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(new[] { "cacheOutcome", "candidateKey", "managedFileName", "performanceRecipe", "pin",
                "recordedUtc", "repetitions", "terminalStatus" }, wire.EnumerateObject().Select(field => field.Name)
                .OrderBy(name => name, StringComparer.Ordinal));
        }
        else Assert.Null(result.Observation);
        Assert.Equal(before, File.Exists(database) ? File.ReadAllBytes(database) : null);
        Assert.Empty(_store.Load().Performance);
    }

    [Fact]
    public void Managed_model_read_lease_rejects_missing_models_and_unsafe_names()
    {
        const string fileName = "lease-check.gguf";
        byte[] payload = Encoding.UTF8.GetBytes("managed payload");
        string linkPath = Path.Combine(_models, fileName);
        using (FileStream? missing = _service.TryOpenManagedFileReadLease(fileName, payload.Length))
            Assert.Null(missing);
        Assert.False(_service.IsManagedFilePathCurrent("../outside.gguf", payload.Length));

        File.WriteAllBytes(linkPath, payload);
        using (FileStream? accepted = _service.TryOpenManagedFileReadLease(fileName, payload.Length))
            Assert.NotNull(accepted);

        File.Delete(linkPath);
        Assert.False(_service.IsManagedFilePathCurrent(fileName, payload.Length));
    }

    [Fact]
    public async Task Candidate_snapshot_read_lease_pins_the_exact_bytes_until_comparison_finishes()
    {
        using CandidateEvidenceIdentityReadLease? pinned = await _service.TryCaptureSnapshotReadLeaseAsync(
            _candidate.Key, "model.gguf", CancellationToken.None);
        Assert.NotNull(pinned);
        Assert.Equal((await Snapshot())!.LocalSha256, pinned.Identity.LocalSha256);

        string path = Path.Combine(_models, "model.gguf");
        Assert.ThrowsAny<IOException>(() =>
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        });

        pinned.Dispose();
        File.WriteAllText(path, "payload-changed");
        Assert.Null(await _service.TryCaptureSnapshotAsync(_candidate.Key, "model.gguf", CancellationToken.None));
    }

    [Fact]
    public async Task MatchingCompleteIndependentRecordsPermitOnlyFurtherReviewAndSurviveRestart()
    {
        CandidateEvidenceIdentity snapshot = (await Snapshot())!;
        Assert.NotNull(snapshot);
        Assert.True(await _service.TryCommitQualityAsync(Quality(snapshot), CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(snapshot), CancellationToken.None));
        var restarted = new CandidateEvidenceService(new ModelDiscoveryCatalogStore(_state),
            new CandidateEvidenceStore(_state), _models, () => Now);
        Assert.Equal(CandidateEligibilityOutcome.EligibleForFurtherReview, await Eligibility(restarted));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Job_eligibility_cannot_borrow_a_competing_valid_receipt(bool replaceQuality, bool tie)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        CandidatePerformanceEvidence performance = Performance(identity);
        Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(performance, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.EligibleForFurtherReview, await ExactEligibility(quality, performance));

        _observationClock = tie ? Now : Now.AddSeconds(1);
        CandidateQualityEvidence otherQuality = Quality(identity);
        CandidatePerformanceEvidence otherPerformance = Performance(identity);
        if (replaceQuality) Assert.True(await _service.TryCommitQualityAsync(otherQuality, CancellationToken.None));
        else Assert.True(await _service.TryCommitPerformanceAsync(otherPerformance, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, performance));
    }

    [Fact]
    public async Task Eligibility_requires_both_exact_receipt_payloads_not_only_matching_timestamps()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        CandidatePerformanceEvidence performance = Performance(identity);
        Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(performance, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(null, performance));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, null));
        CandidateQualityEvidence otherQuality = StoredQuality()!;
        otherQuality.InvocationId = Guid.NewGuid().ToString("N");
        CandidatePerformanceEvidence otherPerformance = StoredPerformance()!;
        otherPerformance.Metrics[0].Value += 1;
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(otherQuality, performance));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, otherPerformance));
        Assert.Equal(CandidateEligibilityOutcome.EligibleForFurtherReview, await ExactEligibility(quality, performance));
    }

    [Fact]
    public async Task Eligibility_observes_post_read_ledger_and_current_publisher_provenance()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        CandidatePerformanceEvidence performance = Performance(identity);
        Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(performance, CancellationToken.None));
        var later = Performance(identity);
        later.RecordedUtc = Now.AddSeconds(1);
        int reads = 0;
        _readObservationClock = () =>
        {
            reads++;
            _store.AddPerformance(later);
            return later.RecordedUtc;
        };
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, performance));
        Assert.Equal(1, reads);

        _readObservationClock = () =>
        {
            _candidate.Disposition = "stale";
            _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { _candidate } });
            return later.RecordedUtc;
        };
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, later));
    }

    [Fact]
    public async Task Eligibility_refuses_future_attempts_and_propagates_retirement_after_byte_verification()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        CandidatePerformanceEvidence performance = Performance(identity);
        Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(performance, CancellationToken.None));
        _observationClock = Now.AddTicks(-1);
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, performance));
        using var cts = new CancellationTokenSource();
        _readObservationClock = () => { cts.Cancel(); return Now; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExactEligibility(quality, performance, cts.Token));
    }

    [Fact]
    public async Task FinalQualityPersistenceGateRechecksGamingAndCancellation()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.False(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None, () => true));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.TryCommitQualityAsync(
            Quality(identity), cts.Token, () => { cts.Cancel(); return false; }));
        Assert.Empty(_store.Load().Quality);
    }

    [Fact]
    public async Task FinalPerformancePersistenceGateRechecksGamingAndCancellation()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.False(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None, () => true));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.TryCommitPerformanceAsync(
            Performance(identity), cts.Token, () => { cts.Cancel(); return false; }));
        Assert.Empty(_store.Load().Performance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_quality_writer_cannot_publish_after_gaming_or_cancellation(bool cancel)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        byte[] retained = await File.ReadAllBytesAsync(Path.Combine(_state, CandidateEvidenceStore.FileName));
        using var ledgerHeld = new ManualResetEventSlim();
        using var releaseLedger = new ManualResetEventSlim();
        using var writerReachedLedger = new ManualResetEventSlim();
        using var stopped = new CancellationTokenSource();
        int paused = 0;
        Thread? writerThread = null;
        Task holder = Task.Run(() => CandidateEvidenceStore.WithGate(() =>
        {
            ledgerHeld.Set();
            Assert.True(releaseLedger.Wait(TimeSpan.FromSeconds(10)));
            return true;
        }));
        Task<bool>? writer = null;
        try
        {
            Assert.True(ledgerHeld.Wait(TimeSpan.FromSeconds(5)));
            writer = Task.Run(() => _service.TryCommitQualityAsync(Quality(identity), stopped.Token, () =>
            {
                bool gaming = Volatile.Read(ref paused) == 1;
                writerThread = Thread.CurrentThread;
                writerReachedLedger.Set();
                return gaming;
            }));
            Assert.True(writerReachedLedger.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => writerThread is { } thread
                && thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(5)));
            if (cancel) stopped.Cancel();
            else Volatile.Write(ref paused, 1);
        }
        finally
        {
            releaseLedger.Set();
            await holder;
        }

        Assert.NotNull(writer);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer!);
        else Assert.False(await writer!);
        Assert.Equal(retained, await File.ReadAllBytesAsync(Path.Combine(_state, CandidateEvidenceStore.FileName)));
        Assert.Empty(Directory.GetFiles(_state, CandidateEvidenceStore.FileName + ".*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_performance_writer_cannot_publish_after_gaming_or_cancellation(bool cancel)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        byte[] retained = await File.ReadAllBytesAsync(Path.Combine(_state, CandidateEvidenceStore.FileName));
        using var ledgerHeld = new ManualResetEventSlim();
        using var releaseLedger = new ManualResetEventSlim();
        using var writerReachedLedger = new ManualResetEventSlim();
        using var stopped = new CancellationTokenSource();
        int paused = 0;
        Thread? writerThread = null;
        Task holder = Task.Run(() => CandidateEvidenceStore.WithGate(() =>
        {
            ledgerHeld.Set();
            Assert.True(releaseLedger.Wait(TimeSpan.FromSeconds(10)));
            return true;
        }));
        Task<bool>? writer = null;
        try
        {
            Assert.True(ledgerHeld.Wait(TimeSpan.FromSeconds(5)));
            writer = Task.Run(() => _service.TryCommitPerformanceAsync(Performance(identity), stopped.Token, () =>
            {
                bool gaming = Volatile.Read(ref paused) == 1;
                writerThread = Thread.CurrentThread;
                writerReachedLedger.Set();
                return gaming;
            }));
            Assert.True(writerReachedLedger.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => writerThread is { } thread
                && thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(5)));
            if (cancel) stopped.Cancel();
            else Volatile.Write(ref paused, 1);
        }
        finally
        {
            releaseLedger.Set();
            await holder;
        }

        Assert.NotNull(writer);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer!);
        else Assert.False(await writer!);
        Assert.Equal(retained, await File.ReadAllBytesAsync(Path.Combine(_state, CandidateEvidenceStore.FileName)));
        Assert.Empty(Directory.GetFiles(_state, CandidateEvidenceStore.FileName + ".*.tmp"));
    }

    [Fact]
    public async Task Performance_publication_retires_changed_provenance_after_initial_bytes_verification()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        int observations = 0;
        bool saved = await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None, () =>
        {
            if (++observations == 1)
            {
                _candidate.Disposition = "ignored";
                _candidate.IgnoredUtc = Now;
                _catalog.Save(new ModelDiscoveryCatalog { Candidates = new() { _candidate } });
            }
            return false;
        });
        Assert.False(saved);
        Assert.Empty(_store.Load().Performance);
    }

    [Fact]
    public async Task Performance_writer_holds_the_checked_read_lease_through_publication()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        int observations = 0;
        var path = Path.Combine(_models, identity.ManagedFileName);
        bool saved = await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None, () =>
        {
            if (++observations > 1)
            {
                Assert.ThrowsAny<IOException>(() =>
                {
                    using var competing = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                });
            }
            return false;
        });
        Assert.True(saved);
        Assert.True(observations > 1);
        Assert.Single(_store.Load().Performance);
        using var nowWritable = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    [Fact]
    public async Task LegacyPerformanceRemainsReadableButCannotQualify()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        CandidatePerformanceEvidence legacy = Performance(identity);
        legacy.RecordVersion = 1;
        Assert.True(await _service.TryCommitPerformanceAsync(legacy, CancellationToken.None));
        Assert.Single(_store.Load().Performance);
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task ArbitraryPerformanceWorkloadCannotBePersisted()
    {
        CandidatePerformanceEvidence evidence = Performance((await Snapshot())!);
        evidence.WorkloadId = "invented";
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(evidence));
        evidence = Performance((await Snapshot())!);
        evidence.Environment.WorkloadFingerprint = "arbitrary";
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(evidence));
    }

    [Fact]
    public async Task LegacyV1QualityRemainsReadableButCannotAuthorizeEligibility()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence legacy = Quality(identity);
        legacy.RecordVersion = 1;
        legacy.Environment = null;
        legacy.ExecutionStatus = string.Empty;
        foreach (CandidateQualityCaseResult item in legacy.Cases) item.FinishReason = string.Empty;
        Assert.True(await _service.TryCommitQualityAsync(legacy, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        Assert.Single(_store.Load().Quality);
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task Historical_general_chat_v1_remains_readable_but_cannot_authorize_v2_eligibility()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence historical = GeneralChatQuality(identity, historicalV1: true);
        Assert.True(await _service.TryCommitQualityAsync(historical, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));

        CandidateEvaluationProfileDefinition current = CandidateEvaluationProfileCatalog.GeneralChat;
        historical.Environment!.WorkloadFingerprint = current.QualityWorkloadFingerprint;
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await _service.CheckEligibilityAsync(
            _candidate.Key, "model.gguf", current.Capability, current.QualitySuiteId,
            current.QualitySuiteVersion, current.QualitySuiteSha256, historical,
            StoredPerformance(), CancellationToken.None));
    }

    [Fact]
    public async Task InventedSuiteHashAndWrongPerformanceWorkloadCannotAuthorizeEligibility()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await _service.CheckEligibilityAsync(
            _candidate.Key, "model.gguf", CandidateTextQualitySuite.Capability, CandidateTextQualitySuite.Id,
            CandidateTextQualitySuite.Version, new string('b', 64), StoredQuality(), StoredPerformance(),
            CancellationToken.None));
        CandidatePerformanceEvidence wrongPerformance = StoredPerformance()!;
        wrongPerformance.Environment.WorkloadFingerprint = "another-performance-workload";
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await _service.CheckEligibilityAsync(
            _candidate.Key, "model.gguf", CandidateTextQualitySuite.Capability, CandidateTextQualitySuite.Id,
            CandidateTextQualitySuite.Version, SuiteHash, StoredQuality(), wrongPerformance,
            CancellationToken.None));
    }

    [Fact]
    public async Task QualityOnlyAndPerformanceOnlyAreIneligible()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        CandidatePerformanceEvidence performance = Performance(identity);
        Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        var otherStore = new CandidateEvidenceStore(Path.Combine(_root, "other-state"));
        var other = new CandidateEvidenceService(_catalog, otherStore, _models, () => Now);
        Assert.True(await other.TryCommitPerformanceAsync(performance, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, performance));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, performance, service: other));
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("inconclusive")]
    [InlineData("error")]
    [InlineData("missing")]
    [InlineData("cancelled")]
    [InlineData("truncated")]
    [InlineData("external")]
    [InlineData("incomplete")]
    public async Task UnsafeQualityOutcomeNeverPasses(string defect)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        switch (defect)
        {
            case "fail": quality.Cases[0].Outcome = "fail"; quality.PassCount--; quality.FailCount++; break;
            case "inconclusive": quality.Cases[0].Outcome = "inconclusive"; quality.PassCount--; quality.InconclusiveCount++; break;
            case "error": quality.Cases[0].Outcome = "error"; quality.PassCount--; quality.ErrorCount++; break;
            case "missing": quality.Cases.RemoveAt(quality.Cases.Count - 1); quality.PassCount--; quality.Completed = false; quality.ExecutionStatus = "Failed"; break;
            case "cancelled": quality.Cancelled = true; quality.Completed = false; quality.ExecutionStatus = "Cancelled"; break;
            case "truncated": quality.Truncated = true; break;
            case "external": quality.ExternalFallbackUsed = true; break;
            case "incomplete": quality.Completed = false; quality.ExecutionStatus = "Failed"; break;
        }
        if (defect == "external") Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(quality));
        else Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("truncated")]
    [InlineData("external")]
    [InlineData("incomplete")]
    public async Task PartialPerformanceNeverPasses(string defect)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidatePerformanceEvidence performance = Performance(identity);
        switch (defect)
        {
            case "cancelled": performance.Cancelled = true; performance.Completed = false; performance.ExecutionStatus = "Cancelled"; break;
            case "truncated": performance.Truncated = true; break;
            case "external": performance.ExternalFallbackUsed = true; break;
            case "incomplete": performance.Completed = false; performance.ExecutionStatus = "Failed"; break;
        }
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        if (defect is "external" or "truncated")
            Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(performance));
        else Assert.True(await _service.TryCommitPerformanceAsync(performance, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task NewerFailedEvidenceSupersedesPriorPassingEvidence()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.EligibleForFurtherReview, await Eligibility());
        CandidateQualityEvidence failed = Quality(identity);
        failed.Cases[0].Outcome = "fail";
        failed.PassCount--;
        failed.FailCount = 1;
        Assert.True(await _service.TryCommitQualityAsync(failed, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task Reliability_cohort_without_an_environment_stays_unavailable()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        _store.AddQuality(Quality(identity));

        CandidateQualityReliabilityCohort cohort = _service.BuildQualityReliabilityCohort(
            identity, null, minimumQualityPassRateBasisPoints: 7500, minimumQualityRunCount: 1);

        Assert.Equal(CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1, cohort.EstimatorId);
        Assert.Equal(0, cohort.AttemptCount);
        Assert.Null(cohort.ReliabilityBasisPoints);
        Assert.False(cohort.AccountingComplete);
        Assert.False(cohort.MeetsMinimumRunCount);
    }

    [Fact]
    public async Task ReliabilityCohortCountsUniqueFailedAttemptsAndRequiresExactThreshold()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        _store.AddQuality(Quality(identity));
        CandidateQualityEvidence failed = Quality(identity);
        failed.Cases[0].Outcome = "fail";
        failed.PassCount--;
        failed.FailCount++;
        _store.AddQuality(failed);

        CandidateQualityReliabilityCohort cohort = _service.BuildQualityReliabilityCohort(
            identity, Environment(), minimumQualityPassRateBasisPoints: 7500, minimumQualityRunCount: 2);

        Assert.Equal(CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1, cohort.EstimatorId);
        Assert.Equal(2, cohort.AttemptCount);
        Assert.Equal(1, cohort.SuccessfulRunCount); // critical-case failure is never a success
        Assert.Equal(5000, cohort.ReliabilityBasisPoints);
        Assert.True(cohort.AccountingComplete);
        Assert.True(cohort.MeetsMinimumRunCount);
    }

    [Theory]
    [InlineData("stop", 1)]
    [InlineData("missing", 0)]
    [InlineData("invalid", 0)]
    [InlineData("error", 0)]
    public async Task GeneralChatReliabilityRequiresNaturalTerminalEvenForWrongAnswer(string finish, int successes)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence attempt = GeneralChatQuality(identity);
        CandidateQualityCaseResult wrongAnswer = attempt.Cases.First(result => !result.Critical);
        wrongAnswer.Outcome = "fail";
        wrongAnswer.FinishReason = finish;
        attempt.PassCount--;
        attempt.FailCount++;
        _store.AddQuality(attempt);

        CandidateQualityReliabilityCohort cohort = _service.BuildQualityReliabilityCohort(
            identity, GeneralChatEnvironment(), minimumQualityPassRateBasisPoints: 9000, minimumQualityRunCount: 5);

        Assert.Equal(1, cohort.AttemptCount);
        Assert.Equal(successes, cohort.SuccessfulRunCount);
        Assert.True(cohort.AccountingComplete);
        Assert.False(cohort.MeetsMinimumRunCount);
        Assert.Null(cohort.ReliabilityBasisPoints);
    }

    [Fact]
    public async Task LegacyOrUnscopedAttemptMakesReliabilityAccountingIncomplete()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        _store.AddQuality(Quality(identity));
        _store.AddQuality(Quality(identity));
        CandidateQualityEvidence legacy = Quality(identity);
        legacy.RecordVersion = 2;
        legacy.InvocationId = string.Empty;
        legacy.QualityProfileId = string.Empty;
        legacy.QualityProfileVersion = 0;
        legacy.QualityProfileSha256 = string.Empty;
        _store.AddQuality(legacy);

        CandidateQualityReliabilityCohort withLegacy = _service.BuildQualityReliabilityCohort(
            identity, Environment(), minimumQualityPassRateBasisPoints: 10000, minimumQualityRunCount: 2);
        Assert.False(withLegacy.AccountingComplete);
        Assert.Null(withLegacy.ReliabilityBasisPoints);
        Assert.False(withLegacy.MeetsMinimumRunCount);
        Assert.Equal(2, withLegacy.AttemptCount); // legacy remains readable, never counted as a distinct run

        CandidateQualityEvidence unscoped = new()
        {
            RecordVersion = 3,
            InvocationId = Guid.NewGuid().ToString("N"),
            Identity = identity,
            Capability = CandidateTextQualitySuite.Capability,
            SuiteId = CandidateTextQualitySuite.Id,
            SuiteVersion = CandidateTextQualitySuite.Version,
            SuiteSha256 = CandidateTextQualitySuite.Sha256,
            QualityProfileId = CandidateTextQualitySuite.ProfileId,
            QualityProfileVersion = CandidateTextQualitySuite.ProfileVersion,
            QualityProfileSha256 = CandidateTextQualitySuite.ProfileSha256,
            ExecutionStatus = "Unavailable",
            ExpectedCaseCount = CandidateTextQualitySuite.Cases.Count,
            RecordedUtc = Now
        };
        _store.AddQuality(unscoped);

        CandidateQualityReliabilityCohort withUnknownScope = _service.BuildQualityReliabilityCohort(
            identity, Environment(), minimumQualityPassRateBasisPoints: 10000, minimumQualityRunCount: 2);
        Assert.False(withUnknownScope.AccountingComplete);
        Assert.Null(withUnknownScope.ReliabilityBasisPoints);
    }

    [Fact]
    public async Task LegacyV1SuiteOverlapWithDifferentCaseCountStillInvalidatesCohort()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        _store.AddQuality(Quality(identity));
        _store.AddQuality(Quality(identity));
        CandidateQualityEvidence legacy = Quality(identity);
        legacy.RecordVersion = 1;
        legacy.ExpectedCaseCount++;
        _store.AddQuality(legacy);

        CandidateQualityReliabilityCohort cohort = _service.BuildQualityReliabilityCohort(
            identity, Environment(), minimumQualityPassRateBasisPoints: 10000,
            minimumQualityRunCount: 2);

        Assert.False(cohort.AccountingComplete);
        Assert.Null(cohort.ReliabilityBasisPoints);
        Assert.False(cohort.MeetsMinimumRunCount);
        Assert.Equal(2, cohort.AttemptCount);
    }

    [Fact]
    public async Task OtherHardwareEnvironmentDoesNotJoinAnExactReliabilityCohort()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence differentMachine = Quality(identity);
        differentMachine.Environment = Environment("gpu-other");
        differentMachine.Cases[0].Outcome = "fail";
        differentMachine.PassCount--;
        differentMachine.FailCount++;
        _store.AddQuality(differentMachine);

        CandidateQualityReliabilityCohort cohort = _service.BuildQualityReliabilityCohort(
            identity, Environment(), minimumQualityPassRateBasisPoints: 10000, minimumQualityRunCount: 2);

        Assert.Equal(0, cohort.AttemptCount);
        Assert.Equal(0, cohort.SuccessfulRunCount);
        Assert.Null(cohort.ReliabilityBasisPoints);
        Assert.True(cohort.AccountingComplete);
        Assert.False(cohort.MeetsMinimumRunCount);
    }

    [Fact]
    public async Task WrongQualityProfileDoesNotJoinTheSupportedReliabilityCohort()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence wrongProfile = Quality(identity);
        wrongProfile.QualityProfileId = "parux.other.profile";
        CandidateEvidenceLedger mixedScope = new() { Quality = [wrongProfile] };

        CandidateQualityReliabilityCohort cohort = _service.BuildQualityReliabilityCohort(
            identity, Environment(), minimumQualityPassRateBasisPoints: 10000,
            minimumQualityRunCount: 2, knownLedger: mixedScope);

        Assert.Equal(0, cohort.AttemptCount);
        Assert.Null(cohort.ReliabilityBasisPoints);
        Assert.True(cohort.AccountingComplete);
        Assert.False(cohort.MeetsMinimumRunCount);
    }

    [Fact]
    public async Task CandidateComparisonUsesOnlyExactCandidatesAndCompleteScopedEvidence()
    {
        CandidateEvidenceIdentity candidate = (await Snapshot())!;
        ModelDiscoveryCandidate referenceCatalogEntry = AddComparisonCandidate("org/reference", "reference.gguf");
        CandidateEvidenceIdentity reference = (await _service.TryCaptureSnapshotAsync(
            referenceCatalogEntry.Key, "reference.gguf", CancellationToken.None))!;

        for (int run = 0; run < 3; run++)
        {
            CandidateQualityEvidence candidateQuality = Quality(candidate);
            candidateQuality.RecordedUtc = Now.AddSeconds(run);
            _store.AddQuality(candidateQuality);
            CandidateQualityEvidence referenceQuality = Quality(reference);
            referenceQuality.RecordedUtc = Now.AddSeconds(run);
            _store.AddQuality(referenceQuality);
        }

        CandidatePerformanceEvidence candidatePerformance = PerformanceWithDecode(candidate, 105);
        candidatePerformance.RecordedUtc = Now.AddMinutes(1);
        CandidatePerformanceEvidence referencePerformance = Performance(reference);
        referencePerformance.RecordedUtc = Now.AddMinutes(2);
        _store.AddPerformance(candidatePerformance);
        _store.AddPerformance(referencePerformance);

        CandidateUtilityComparisonResult result = await _service.CompareCandidateToReferenceCandidateAsync(
            UtilityPolicy(), candidate.CandidateKey, candidate.ManagedFileName,
            reference.CandidateKey, reference.ManagedFileName, Environment(), PerformanceEnvironment(),
            CancellationToken.None);

        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
        Assert.Equal("candidate_meets_reference_margin", result.ReasonCode);
    }

    [Fact]
    public async Task CandidateComparisonWithoutReferenceEvidenceProducesNoWinner()
    {
        CandidateEvidenceIdentity candidate = (await Snapshot())!;
        ModelDiscoveryCandidate referenceCatalogEntry = AddComparisonCandidate("org/reference", "reference.gguf");
        CandidateEvidenceIdentity reference = (await _service.TryCaptureSnapshotAsync(
            referenceCatalogEntry.Key, "reference.gguf", CancellationToken.None))!;
        for (int run = 0; run < 3; run++)
        {
            CandidateQualityEvidence candidateQuality = Quality(candidate);
            candidateQuality.RecordedUtc = Now.AddSeconds(run);
            _store.AddQuality(candidateQuality);
        }
        _store.AddPerformance(Performance(candidate));

        CandidateUtilityComparisonResult result = await _service.CompareCandidateToReferenceCandidateAsync(
            UtilityPolicy(), candidate.CandidateKey, candidate.ManagedFileName,
            reference.CandidateKey, reference.ManagedFileName, Environment(), PerformanceEnvironment(),
            CancellationToken.None);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal("quality_insufficient_runs", result.ReasonCode);
    }

    [Fact]
    public async Task ActiveReferenceUsesTheActuallyLoadedDifferentCandidate()
    {
        CandidateEvidenceIdentity candidate = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity active = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedComparisonEvidence(candidate, active);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));

        CandidateUtilityComparisonResult result = await _service.CompareCandidateToActiveReferenceCandidateAsync(
            UtilityPolicy(), candidate.CandidateKey, candidate.ManagedFileName, Environment(),
            PerformanceEnvironment(), source, CancellationToken.None);

        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ActivePairRequiresTheSameReviewedDigestAndLengthAtSameKeyAndName(bool staleDigest, bool staleLength)
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedComparisonEvidence(challenger, incumbent);
        ModelDiscoveryCatalog catalog = _catalog.Load();
        ModelDiscoveryCandidate entry = catalog.Candidates.Single(item => item.Key == challenger.CandidateKey);
        entry.DeclaredSha256 = challenger.LocalSha256;
        entry.DeclaredSizeBytes = challenger.SizeBytes;
        _catalog.Save(catalog);
        ModelDownloadProvenance provenance =
            ModelDownloadProvenanceManifestStore.Get(_models, challenger.ManagedFileName)!;
        provenance.ExpectedSha256 = challenger.LocalSha256;
        provenance.IntegrityStatus = "verified";
        ModelDownloadProvenanceManifestStore.Upsert(_models, challenger.ManagedFileName, provenance);

        var pin = new CandidateUtilityReviewedPublisherPin(staleDigest ? new string('0', 64) : challenger.LocalSha256,
            staleLength ? challenger.SizeBytes + 1 : challenger.SizeBytes);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityComparisonResult result = await _service.CompareCandidateToActiveReferenceCandidateAsync(
            UtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName, Environment(), PerformanceEnvironment(),
            source, CancellationToken.None, reviewedPublisherPin: pin);
        if (staleDigest || staleLength)
        {
            Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
            Assert.Equal("comparison_reviewed_pin_changed", result.ReasonCode);
        }
        else
            Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
        Assert.Null(result.DecodeSpeed);
    }

    [Theory]
    [InlineData(true, true, true, false, true, 0, "none")]
    [InlineData(false, true, true, false, true, 0, "none")]
    [InlineData(true, false, true, false, true, 0, "none")]
    [InlineData(true, true, false, false, true, 0, "none")]
    [InlineData(true, true, true, true, true, 0, "none")]
    [InlineData(true, true, true, false, false, 0, "none")]
    [InlineData(true, true, true, false, true, 2000, "none")]
    [InlineData(true, true, true, false, true, 1, "none")]
    [InlineData(true, true, true, false, true, 0, "active-read-matching-failure")]
    [InlineData(true, true, true, false, true, 0, "active-read-matching-quality")]
    [InlineData(true, true, true, false, true, 0, "active-read-other-hardware")]
    [InlineData(true, true, true, false, true, 0, "response-matching-failure")]
    [InlineData(true, true, true, false, true, 0, "response-other-hardware")]
    [InlineData(true, true, true, false, true, 0, "active-read-incumbent-pin")]
    [InlineData(true, true, true, false, true, 0, "initial-incumbent-case-alias")]
    [InlineData(true, true, true, false, true, 0, "initial-challenger-case-alias")]
    [InlineData(true, true, true, false, true, 0, "active-read-incumbent-case-alias")]
    [InlineData(true, true, true, false, true, 0, "active-read-challenger-case-alias")]
    [InlineData(true, true, true, false, true, 0, "response-incumbent-case-alias")]
    [InlineData(true, true, true, false, true, 0, "response-incumbent-pin")]
    [InlineData(true, true, true, false, true, 0, "response-challenger-pin")]
    [InlineData(true, true, true, false, true, 0, "response-incumbent-length")]
    [InlineData(true, true, true, false, true, 0, "response-other-pin")]
    [InlineData(true, true, true, false, true, 0, "future-quality-challenger")]
    [InlineData(true, true, true, false, true, 0, "future-quality-incumbent")]
    [InlineData(true, true, true, false, true, 0, "future-unrelated-quality")]
    [InlineData(true, true, true, false, true, 0, "quality-at-fence")]
    [InlineData(true, true, true, false, true, 0, "clock-unspecified")]
    [InlineData(true, true, true, false, true, 0, "clock-zero-utc")]
    [InlineData(true, true, true, false, true, 0, "future-performance")]
    [InlineData(true, true, true, true, true, 0, "legacy-unreviewed")]
    public async Task ActiveDecodeComparisonRequiresTwoPublisherPinsAndCurrentScope(
        bool pinIncumbent, bool commonScope, bool expectedIncumbent, bool futureQuality, bool expectedIdentity, int rollbackMilliseconds, string lateWrite)
    {
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        Pin(challenger);
        if (pinIncumbent) Pin(incumbent);

        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        quality.HardwareFingerprint = performance.HardwareFingerprint = EvaluationHardwareFingerprint.CurrentPrefix + new string('a', 64);
        quality.BinaryFingerprint = performance.BinaryFingerprint = RuntimeDependencyFingerprint.Prefix + new string('b', 64);
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        policy.HardwareFingerprint = quality.HardwareFingerprint;
        policy.BinaryFingerprint = quality.BinaryFingerprint;
        foreach (CandidateEvidenceIdentity identity in new[] { challenger, incumbent })
        {
            for (int run = 1; run <= 5; run++)
            {
                CandidateQualityEvidence attempt = GeneralChatQuality(identity);
                attempt.Environment = quality;
                bool futureThisSide = futureQuality || (run == 5
                    && (lateWrite == "future-quality-challenger" && identity == challenger
                        || lateWrite == "future-quality-incumbent" && identity == incumbent));
                attempt.RecordedUtc = lateWrite == "quality-at-fence" && run == 5
                    ? Now : Now.AddSeconds(futureThisSide ? run : -run);
                _store.AddQuality(attempt);
            }
            CandidatePerformanceEvidence sample = identity == challenger ? PerformanceWithDecode(identity, 105) : Performance(identity);
            sample.Environment = identity == incumbent && !commonScope ? PerformanceEnvironment("other-gpu") : performance;
            sample.RecordedUtc = Now.AddSeconds(lateWrite == "future-performance" && identity == challenger ? 1 : -1);
            _store.AddPerformance(sample);
        }
        if (lateWrite == "future-unrelated-quality")
        {
            CandidateQualityEvidence unrelated = GeneralChatQuality(challenger);
            unrelated.RecordedUtc = Now.AddTicks(1);
            unrelated.Environment = new CandidateEvaluationEnvironment
            {
                HardwareFingerprint = EvaluationHardwareFingerprint.CurrentPrefix + new string('c', 64),
                RuntimeFingerprint = quality.RuntimeFingerprint, BinaryFingerprint = quality.BinaryFingerprint,
                ConfigurationFingerprint = quality.ConfigurationFingerprint, WorkloadFingerprint = quality.WorkloadFingerprint
            };
            _store.AddQuality(unrelated);
        }
        if (lateWrite == "clock-unspecified") _observationClock = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
        if (lateWrite == "clock-zero-utc") _observationClock = DateTime.SpecifyKind(default, DateTimeKind.Utc);

        int clockReads = 0;
        if (rollbackMilliseconds > 0)
            _readObservationClock = () => ++clockReads == 1 ? Now : Now.AddMilliseconds(-rollbackMilliseconds);

        bool caseAliasCreated = false;
        void ObserveAlternateSpelling()
        {
            string fileName = lateWrite.Contains("-challenger-", StringComparison.Ordinal)
                ? challenger.ManagedFileName : incumbent.ManagedFileName;
            string original = Path.Combine(_models, fileName);
            string alternate = Path.Combine(_models, fileName.ToUpperInvariant());
            Assert.NotEqual(original, alternate);
            // On a case-insensitive filesystem this spells the existing ordinary file.
            if (File.Exists(alternate)) return;
            File.Copy(original, alternate);
            caseAliasCreated = true;
        }
        if (lateWrite.StartsWith("initial-", StringComparison.Ordinal)) ObserveAlternateSpelling();

        void ChangeAfterComparison()
        {
            if (lateWrite.EndsWith("-case-alias", StringComparison.Ordinal))
            {
                ObserveAlternateSpelling();
                return;
            }
            if (lateWrite.EndsWith("-pin", StringComparison.Ordinal))
            {
                string key = lateWrite switch
                {
                    "response-other-pin" => AddComparisonCandidate("org/third", "third.gguf").Key,
                    "response-challenger-pin" => challenger.CandidateKey,
                    _ => incumbent.CandidateKey
                };
                ModelDiscoveryCatalog catalog = _catalog.Load();
                catalog.Candidates.Single(item => item.Key == key).DeclaredSha256 = new string('0', 64);
                _catalog.Save(catalog);
                return;
            }
            if (lateWrite == "response-incumbent-length")
            {
                File.AppendAllText(Path.Combine(_models, incumbent.ManagedFileName), "changed length");
                return;
            }
            if (lateWrite == "active-read-matching-quality")
            {
                CandidateQualityEvidence attempt = GeneralChatQuality(incumbent);
                attempt.RecordedUtc = Now;
                attempt.Environment = quality;
                attempt.Cases[0].Outcome = "fail";
                attempt.PassCount--;
                attempt.FailCount++;
                _store.AddQuality(attempt);
                return;
            }
            CandidatePerformanceEvidence failed = PerformanceWithDecode(challenger, 105);
            failed.RecordedUtc = Now;
            failed.Completed = false;
            failed.ExecutionStatus = "Failed";
            failed.Environment = lateWrite.EndsWith("other-hardware", StringComparison.Ordinal)
                ? PerformanceEnvironment("other-gpu") : performance;
            _store.AddPerformance(failed);
        }

        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read =>
            {
                if (read == 2 && lateWrite.StartsWith("active-read-", StringComparison.Ordinal)) ChangeAfterComparison();
            }
        };
        CandidateUtilityComparisonResult result = await _service.CompareCandidateToActiveReferenceCandidateAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, quality, performance,
            source, CancellationToken.None,
            expectedDecodeReferencePath: Path.Combine(_models, expectedIncumbent ? "active.gguf" : "another.gguf"),
            expectedDecodeReference: expectedIdentity ? incumbent : challenger,
            reviewedPublisherPin: lateWrite == "legacy-unreviewed" ? null : new(challenger.LocalSha256, challenger.SizeBytes));

        if (lateWrite.EndsWith("-case-alias", StringComparison.Ordinal))
        {
            if (lateWrite.StartsWith("response-", StringComparison.Ordinal))
            {
                Assert.NotNull(result.DecodeSpeed);
                ObserveAlternateSpelling();
                Assert.Equal(!caseAliasCreated,
                    _service.ReadCurrentComparisonDecodeSpeed(result, CancellationToken.None) is not null);
            }
            else if (caseAliasCreated)
            {
                Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
                Assert.Null(result.DecodeSpeed);
                Assert.Null(result.EvidenceRecovery);
                Assert.Null(result.VerifiedActiveReference);
            }
            else
            {
                Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
                Assert.NotNull(result.DecodeSpeed);
            }
            return;
        }

        bool unusableTime = lateWrite is "clock-unspecified" or "clock-zero-utc" or "future-performance";
        bool futureScopedQuality = (futureQuality && lateWrite != "legacy-unreviewed")
            || lateWrite is "future-quality-challenger" or "future-quality-incumbent";
        if (pinIncumbent && commonScope && expectedIncumbent && !futureQuality && expectedIdentity && rollbackMilliseconds == 0
            && !unusableTime && !futureScopedQuality
            && lateWrite is not ("active-read-matching-failure" or "active-read-matching-quality" or "active-read-incumbent-pin"))
        {
            CandidateDecodeSpeedComparison observation = Assert.IsType<CandidateDecodeSpeedComparison>(result.DecodeSpeed);
            Assert.Equal("HigherCandidateMeasuredThroughput", observation.Order);
            Assert.Equal(new DateTimeOffset(Now), observation.VerifiedUtc);
            Assert.True(observation.CandidateRecordedUtc < observation.VerifiedUtc);
            Assert.True(observation.ReferenceRecordedUtc < observation.VerifiedUtc);
        }
        else
            Assert.Null(result.DecodeSpeed);
        if (futureScopedQuality || unusableTime)
        {
            Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
            Assert.Equal(futureScopedQuality ? "quality_evidence_incomplete_or_incomparable"
                : "measurement_time_inconsistent", result.ReasonCode);
            Assert.Null(result.EvidenceRecovery);
        }
        if (lateWrite is "legacy-unreviewed" or "future-unrelated-quality" or "quality-at-fence")
            Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
        if (lateWrite is "active-read-matching-failure" or "active-read-matching-quality")
        {
            Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
            Assert.Equal("comparison_evidence_changed_during_comparison", result.ReasonCode);
            Assert.Null(result.EvidenceRecovery);
        }
        if (lateWrite.StartsWith("response-", StringComparison.Ordinal))
        {
            ChangeAfterComparison();
            CandidateDecodeSpeedComparison? published = _service.ReadCurrentComparisonDecodeSpeed(result, CancellationToken.None);
            if (lateWrite is "response-matching-failure" or "response-incumbent-pin" or "response-challenger-pin"
                or "response-incumbent-length")
                Assert.Null(published);
            else Assert.NotNull(published);
        }
        if (rollbackMilliseconds > 0) Assert.Equal(2, clockReads);
        if (!commonScope) Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        if (lateWrite.EndsWith("-pin", StringComparison.Ordinal) || lateWrite == "response-incumbent-length")
            Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);

        void Pin(CandidateEvidenceIdentity identity)
        {
            ModelDiscoveryCatalog catalog = _catalog.Load();
            ModelDiscoveryCandidate candidate = catalog.Candidates.Single(item => item.Key == identity.CandidateKey);
            candidate.DeclaredSha256 = identity.LocalSha256;
            candidate.DeclaredSizeBytes = identity.SizeBytes;
            _catalog.Save(catalog);
            ModelDownloadProvenance provenance = ModelDownloadProvenanceManifestStore.Get(_models, identity.ManagedFileName)!;
            provenance.ExpectedSha256 = identity.LocalSha256;
            provenance.IntegrityStatus = "verified";
            provenance.FileLastWriteUtc = File.GetLastWriteTimeUtc(Path.Combine(_models, identity.ManagedFileName));
            ModelDownloadProvenanceManifestStore.Upsert(_models, identity.ManagedFileName, provenance);
        }
    }

    [Theory]
    [InlineData("noncanonical-runtime-tag", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("winner", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("matched-latency-varied", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("tie", "NoWinner", "measured_throughput_tied")]
    [InlineData("latency-miss", "NoWinner", "no_unique_policy_qualified_leader")]
    [InlineData("different-cache-zero", "NoWinner", "performance_cache_conditions_differ")]
    [InlineData("different-cache-fraction", "NoWinner", "performance_cache_conditions_differ")]
    [InlineData("unknown-cache-incumbent", "NoWinner", "performance_cache_conditions_unverified")]
    [InlineData("unknown-cache-challenger", "NoWinner", "performance_cache_conditions_unverified")]
    [InlineData("same-cache-fraction", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("complete-cohort", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("incumbent-case-alias", "NoWinner", "installed_candidate_unavailable")]
    [InlineData("final-second-case-alias", "NoWinner", "comparison_scope_changed")]
    [InlineData("single-gap-final-case-alias", "NoWinner", "comparison_scope_changed")]
    [InlineData("quality-and-performance-gaps", "NoWinner", CandidateShortlistEvidenceGap.CohortReason)]
    [InlineData("gap-before-censored", "NoWinner", "completion_latency_censored")]
    [InlineData("censored-before-gap", "NoWinner", "completion_latency_censored")]
    [InlineData("gaps-scope-changed", "NoWinner", "comparison_scope_changed")]
    [InlineData("gaps-ledger-changed", "NoWinner", "comparison_scope_changed")]
    [InlineData("missing-row", "NoWinner", "quality_insufficient_runs")]
    [InlineData("quality-challenger", "NoWinner", "quality_insufficient_runs")]
    [InlineData("quality-incumbent", "NoWinner", "quality_insufficient_runs")]
    [InlineData("shared-incumbent-gap", "NoWinner", "quality_insufficient_runs")]
    [InlineData("quality-both", "NoWinner", "quality_insufficient_runs")]
    [InlineData("single-gap-stale-host", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("single-gap-stale-file", "NoWinner", "installed_candidate_unavailable")]
    [InlineData("single-gap-replaced-launch", "NoWinner", "comparison_scope_changed")]
    [InlineData("single-gap-stale-adapter", "NoWinner", "comparison_scope_changed")]
    [InlineData("single-gap-stale-ledger", "NoWinner", "comparison_scope_changed")]
    [InlineData("single-gap-stale-review", "NoWinner", "comparison_scope_changed")]
    [InlineData("quality-future", "NoWinner", "quality_evidence_incomplete_or_incomparable")]
    [InlineData("mixed-host", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-hardware", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-unavailable", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-runtime", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-dependencies", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-configuration", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-retired-file", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-retired-hardware", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-retired-ledger", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-retired-visit", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("diagnostic-retired-launch", "NoWinner", "comparison_environment_not_exact")]
    [InlineData("scope-changed", "NoWinner", "comparison_scope_changed")]
    [InlineData("planning-profile-changed", "NoWinner", "comparison_scope_changed")]
    [InlineData("final-profile-changed", "NoWinner", "comparison_scope_changed")]
    [InlineData("ledger-await-other-candidate", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("ledger-await-other-device", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("ledger-await-selected-attempt", "NoWinner", "comparison_scope_changed")]
    [InlineData("ledger-await-incumbent-quality", "NoWinner", "comparison_scope_changed")]
    [InlineData("ledger-await-legacy-incumbent", "NoWinner", "comparison_scope_changed")]
    [InlineData("ledger-await-global-retention", "NoWinner", "comparison_scope_changed")]
    [InlineData("ledger-await-invalid-document", "NoWinner", "shortlist_evidence_unavailable")]
    [InlineData("final-scope-new-attempt", "NoWinner", "comparison_scope_changed")]
    [InlineData("final-clock-new-attempt", "NoWinner", "comparison_scope_changed")]
    [InlineData("first-host-launch-replaced", "NoWinner", "comparison_scope_changed")]
    [InlineData("planning-launch-replaced", "NoWinner", "comparison_scope_changed")]
    [InlineData("final-host-launch-replaced", "NoWinner", "comparison_scope_changed")]
    [InlineData("final-adapter-replaced", "NoWinner", "comparison_scope_changed")]
    [InlineData("stable-adapter", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("final-scope-launch-replaced", "NoWinner", "comparison_scope_changed")]
    [InlineData("initial-non-utc", "NoWinner", "measurement_time_inconsistent")]
    [InlineData("final-non-utc", "NoWinner", "measurement_time_inconsistent")]
    [InlineData("future-speed", "NoWinner", "measurement_time_inconsistent")]
    [InlineData("quality-retention-limit", "NoWinner", "comparison_ledger_retention_limit")]
    [InlineData("performance-retention-limit", "NoWinner", "comparison_ledger_retention_limit")]
    [InlineData("quality-byte-retention", "NoWinner", "comparison_ledger_retention_limit")]
    [InlineData("performance-byte-retention", "NoWinner", "comparison_ledger_retention_limit")]
    [InlineData("clock-reversed", "NoWinner", "measurement_time_inconsistent")]
    [InlineData("uncensored", "NoWinner", "shortlist_requires_standard_candidate")]
    [InlineData("custom-licence", "NoWinner", "shortlist_requires_standard_candidate")]
    [InlineData("changed-lane", "NoWinner", "shortlist_requires_standard_candidate")]
    [InlineData("unbound-desktop", "NoWinner", "shortlist_reviewed_pin_missing")]
    [InlineData("previous-digest", "NoWinner", "shortlist_reviewed_pin_changed")]
    [InlineData("previous-length", "NoWinner", "shortlist_reviewed_pin_changed")]
    [InlineData("trending-match", "ReviewOnly", "one_meets_policy_for_review")]
    [InlineData("trending-expired", "NoWinner", "not_current_trending_cohort")]
    [InlineData("trending-expired-at-verification", "NoWinner", "trending_cohort_changed")]
    [InlineData("trending-future", "NoWinner", "not_current_trending_cohort")]
    [InlineData("trending-digest-changed", "NoWinner", "trending_publisher_pin_mismatch")]
    [InlineData("trending-size-changed", "NoWinner", "trending_publisher_pin_mismatch")]
    public async Task Measured_shortlist_never_ranks_an_incomplete_or_mixed_scope(
        string scenario, string disposition, string reason)
    {
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        CandidateEvidenceIdentity? second = null;
        bool singleGap = scenario.StartsWith("single-gap-", StringComparison.Ordinal);
        bool repairCohort = scenario is "quality-and-performance-gaps" or "gap-before-censored"
            or "censored-before-gap" or "gaps-scope-changed" or "gaps-ledger-changed";
        if (repairCohort || scenario == "ledger-await-other-candidate" || scenario is "complete-cohort" or "final-second-case-alias" or "missing-row" or "shared-incumbent-gap" or "different-cache-zero" or "different-cache-fraction" or "same-cache-fraction")
        {
            ModelDiscoveryCandidate secondCandidate = AddComparisonCandidate("org/second", "second.gguf");
            second = (await _service.TryCaptureSnapshotAsync(secondCandidate.Key, "second.gguf", CancellationToken.None))!;
        }
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        quality.HardwareFingerprint = performance.HardwareFingerprint = EvaluationHardwareFingerprint.CurrentPrefix + new string('a', 64);
        quality.BinaryFingerprint = performance.BinaryFingerprint = RuntimeDependencyFingerprint.Prefix + new string('b', 64);
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        policy.HardwareFingerprint = quality.HardwareFingerprint;
        policy.BinaryFingerprint = quality.BinaryFingerprint;
        if (scenario != "noncanonical-runtime-tag")
            policy.RuntimeFingerprint = quality.RuntimeFingerprint = performance.RuntimeFingerprint = "text-cuda:b12345";
        var identities = new List<CandidateEvidenceIdentity> { challenger, incumbent };
        if (second is not null) identities.Add(second);
        foreach (CandidateEvidenceIdentity identity in identities)
        {
            ModelDiscoveryCatalog catalog = _catalog.Load();
            ModelDiscoveryCandidate candidate = catalog.Candidates.Single(item => item.Key == identity.CandidateKey);
            candidate.DeclaredSha256 = identity.LocalSha256;
            candidate.DeclaredSizeBytes = identity.SizeBytes;
            _catalog.Save(catalog);
            ModelDownloadProvenance provenance = ModelDownloadProvenanceManifestStore.Get(_models, identity.ManagedFileName)!;
            provenance.ExpectedSha256 = identity.LocalSha256;
            provenance.IntegrityStatus = "verified";
            provenance.FileLastWriteUtc = File.GetLastWriteTimeUtc(Path.Combine(_models, identity.ManagedFileName));
            ModelDownloadProvenanceManifestStore.Upsert(_models, identity.ManagedFileName, provenance);
            if (identity == challenger && scenario is ("uncensored" or "custom-licence"))
                ChangeChallengerAdmission(scenario);
            if (identity == second && scenario is ("missing-row" or "censored-before-gap")
                || identity == challenger && repairCohort && scenario != "censored-before-gap") continue;
            int runs = scenario == "quality-both" ||
                (scenario is "quality-challenger" or "quality-future" || singleGap) && identity == challenger ||
                (scenario is "quality-incumbent" or "shared-incumbent-gap") && identity == incumbent ? 1 : 5;
            for (int run = 1; run <= runs; run++)
            {
                CandidateQualityEvidence attempt = GeneralChatQuality(identity);
                attempt.Environment = quality;
                attempt.RecordedUtc = Now.AddSeconds(scenario == "quality-future" && identity == challenger ? run : -run);
                _store.AddQuality(attempt);
            }
            if (identity == second && scenario is ("quality-and-performance-gaps" or "gaps-scope-changed" or "gaps-ledger-changed"))
                continue;
            CandidatePerformanceEvidence sample = identity == challenger
                ? PerformanceWithDecode(identity, scenario == "tie" ? 100 : 105)
                : Performance(identity);
            if (identity == challenger && scenario == "matched-latency-varied")
            {
                double[] first = [60, 80, 95], completion = [360, 390, 415];
                for (int i = 0; i < sample.Samples.Count; i++)
                {
                    sample.Samples[i].TimeToFirstTokenMilliseconds = first[i];
                    sample.Samples[i].CompletionMilliseconds = completion[i];
                }
                sample.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId)
                    .Value = first.Average();
                sample.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.CompletionMillisecondsId)
                    .Value = completion.Average();
            }
            if (identity == challenger && scenario == "latency-miss")
            {
                foreach (CandidatePerformanceSample repetition in sample.Samples)
                    repetition.CompletionMilliseconds = 450;
                sample.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.CompletionMillisecondsId).Value = 450;
            }
            if (scenario is ("different-cache-zero" or "different-cache-fraction" or "same-cache-fraction"
                or "unknown-cache-incumbent" or "unknown-cache-challenger"))
            {
                // Known equal shares against the same reference are transitive, including across tokenizers.
                CandidatePerformanceSample repetition = sample.Samples[1];
                int reuse = identity != second ? 20 : scenario switch
                {
                    "different-cache-zero" => 0,
                    "different-cache-fraction" => 10,
                    _ => 40
                };
                if (scenario == "same-cache-fraction" && identity == second)
                {
                    repetition.PromptTokens = 40;
                    repetition.PromptMilliseconds = 200;
                }
                bool unknown = (scenario == "unknown-cache-incumbent" && identity == incumbent)
                    || (scenario == "unknown-cache-challenger" && identity == challenger);
                repetition.CachedPromptTokens = unknown ? null : reuse;
                repetition.WholePromptTokens = unknown ? null : repetition.PromptTokens + reuse;
            }
            if (identity == second && scenario == "gap-before-censored"
                || identity == challenger && scenario == "censored-before-gap")
            {
                sample.Samples[1].FinishReason = "length";
                sample.Samples[1].GeneratedTokens = CandidateTextPerformanceWorkload.MaximumGeneratedTokens;
                sample.TokenCount = sample.Samples.Sum(row => (long)row.GeneratedTokens);
                sample.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId).Value =
                    1000d * sample.TokenCount / sample.Samples.Sum(row => row.DecodeMilliseconds);
            }
            sample.Environment = performance;
            sample.RecordedUtc = Now.AddSeconds(scenario == "future-speed" && identity == challenger ? 1 : -1);
            _store.AddPerformance(sample);
        }

        if (scenario is "quality-retention-limit" or "performance-retention-limit")
        {
            CandidateEvidenceLedger ledger = _store.Load();
            int initial = scenario == "quality-retention-limit" ? ledger.Quality.Count : ledger.Performance.Count;
            for (int n = initial; n < CandidateEvidenceStore.MaximumRecordsPerKind; n++)
            {
                if (scenario == "quality-retention-limit")
                {
                    CandidateQualityEvidence extra = GeneralChatQuality(challenger);
                    extra.Environment = quality;
                    extra.RecordedUtc = Now.AddSeconds(-n - 100);
                    ledger.Quality.Add(extra);
                }
                else
                {
                    CandidatePerformanceEvidence extra = PerformanceWithDecode(challenger, 105);
                    extra.Environment = performance;
                    extra.RecordedUtc = Now.AddSeconds(-n - 100);
                    ledger.Performance.Add(extra);
                }
            }
            File.WriteAllText(Path.Combine(_state, CandidateEvidenceStore.FileName),
                JsonSerializer.Serialize(ledger, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        if (scenario is "quality-byte-retention" or "performance-byte-retention")
        {
            CandidateEvidenceLedger ledger = _store.Load();
            Assert.True(ledger.Quality.Count < CandidateEvidenceStore.MaximumRecordsPerKind);
            Assert.True(ledger.Performance.Count < CandidateEvidenceStore.MaximumRecordsPerKind);
            ledger.SchemaVersion = 2;
            ledger.RetentionLossMask = scenario == "quality-byte-retention" ? 1 : 2;
            File.WriteAllText(Path.Combine(_state, CandidateEvidenceStore.FileName),
                JsonSerializer.Serialize(ledger, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        var fence = new FakeLaunchFence(Path.Combine(_models, incumbent.ManagedFileName))
        {
            Host = new("text-cuda", scenario is "mixed-host" or "single-gap-stale-host" ? "other-gpu" : quality.HardwareFingerprint,
                quality.RuntimeFingerprint, quality.BinaryFingerprint)
        };
        if (scenario.StartsWith("diagnostic-", StringComparison.Ordinal))
        {
            fence.Host = scenario switch
            {
                "diagnostic-unavailable" => null,
                "diagnostic-runtime" => fence.Host! with { RuntimeFingerprint = "text-cuda:b98765" },
                "diagnostic-dependencies" => fence.Host! with { BinaryFingerprint = RuntimeDependencyFingerprint.Prefix + new string('d', 64) },
                "diagnostic-configuration" => fence.Host,
                _ => fence.Host! with { HardwareFingerprint = EvaluationHardwareFingerprint.CurrentPrefix + new string('c', 64) }
            };
            if (scenario == "diagnostic-configuration")
                fence.LiveConfiguration = "ld1-sha256:" + new string('d',64);
            if (scenario == "diagnostic-retired-hardware")
                fence.OnHost = n => { if (n == 2) fence.Host = fence.Host! with { AdapterObservation = "second-adapter" }; };
            if (scenario == "diagnostic-retired-launch")
                fence.OnHost = n => { if (n == 2) fence.ReplaceLaunch(); };
        }
        if (scenario is "final-adapter-replaced" or "stable-adapter" or "single-gap-stale-adapter")
        {
            fence.Host = fence.Host! with { AdapterObservation = "observed-adapter-1" };
            if (scenario is "final-adapter-replaced" or "single-gap-stale-adapter")
                fence.OnHost = read =>
                {
                    if (read == 2) fence.Host = fence.Host! with { AdapterObservation = "observed-adapter-2" };
                };
        }
        if (scenario == "changed-lane")
            fence.OnRead = read => { if (read == 2) ChangeChallengerAdmission("uncensored"); };
        if (scenario == "planning-profile-changed")
            fence.OnPlan = () => _routingRevision += 2;  // Switch profiles and restore: same launch shape, new epoch.
        if (scenario is "planning-launch-replaced" or "single-gap-replaced-launch")
            fence.OnPlan = fence.ReplaceLaunch;
        if (scenario is "single-gap-stale-file" or "diagnostic-retired-file")
        {
            // Keep path, length and metadata; bytes no longer match the reviewed pin.
            fence.OnHost = read =>
            {
                if (read != 1) return;
                string path = Path.Combine(_models, challenger.ManagedFileName);
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                byte[] bytes = File.ReadAllBytes(path);
                bytes[^1] ^= 1;
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, stamp);
            };
        }
        if (scenario is "first-host-launch-replaced" or "final-host-launch-replaced")
            fence.OnHost = read =>
            {
                if (read == (scenario == "first-host-launch-replaced" ? 1 : 2)) fence.ReplaceLaunch();
            };

        if (scenario.StartsWith("ledger-await-", StringComparison.Ordinal))
        {
            CandidateEvidenceIdentity? outside = null;
            if (scenario == "ledger-await-other-candidate")
            {
                ModelDiscoveryCandidate other = AddComparisonCandidate("org/outside", "outside.gguf");
                outside = await _service.TryCaptureSnapshotAsync(other.Key, "outside.gguf", CancellationToken.None);
                Assert.NotNull(outside);
            }

            fence.OnHostAsync = async read =>
            {
                if (read != 2) return;
                await Task.Yield(); // Persist the update after initial analysis and before the final observation.
                switch (scenario)
                {
                    case "ledger-await-other-candidate":
                    case "ledger-await-other-device":
                    case "ledger-await-selected-attempt":
                        var added = PerformanceWithDecode(outside ?? challenger, 105);
                        added.Environment = scenario == "ledger-await-other-device"
                            ? PerformanceEnvironment("other-gpu") : performance;
                        added.RecordedUtc = Now;
                        _store.AddPerformance(added);
                        break;
                    case "ledger-await-incumbent-quality":
                        var changed = GeneralChatQuality(incumbent);
                        changed.Environment = quality;
                        changed.RecordedUtc = Now;
                        _store.AddQuality(changed);
                        break;
                    case "ledger-await-legacy-incumbent":
                        var legacy = Performance(incumbent);
                        legacy.RecordVersion = 1;
                        legacy.RecordedUtc = Now;
                        _store.AddPerformance(legacy);
                        break;
                    case "ledger-await-global-retention":
                        CandidateEvidenceLedger ledger = _store.Load();
                        ledger.SchemaVersion = 2;
                        ledger.RetentionLossMask = 1;
                        File.WriteAllText(Path.Combine(_state, CandidateEvidenceStore.FileName),
                            JsonSerializer.Serialize(ledger, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                        break;
                    case "ledger-await-invalid-document":
                        File.WriteAllText(Path.Combine(_state, CandidateEvidenceStore.FileName), "{ truncated fixture");
                        break;
                }
            };
        }

        void ChangeChallengerAdmission(string change)
        {
            ModelDiscoveryCatalog catalog = _catalog.Load();
            ModelDiscoveryCandidate candidate = catalog.Candidates.Single(item => item.Key == challenger.CandidateKey);
            if (change == "uncensored") candidate.DeclaredTags.Add("uncensored");
            else
            {
                candidate.DeclaredLicense = "custom-terms";
                ModelDownloadProvenance provenance =
                    ModelDownloadProvenanceManifestStore.Get(_models, challenger.ManagedFileName)!;
                provenance.PublisherDeclaredLicense = candidate.DeclaredLicense;
                provenance.ReviewRequired = true;
                provenance.ReviewAcknowledged = true;
                provenance.ReviewAcknowledgedUtc = Now;
                ModelDownloadProvenanceManifestStore.Upsert(_models, challenger.ManagedFileName, provenance);
            }
            _catalog.Save(catalog);
        }

        CandidateUtilityComparisonRequest SelectReviewed(CandidateEvidenceIdentity identity) =>
            new(identity.CandidateKey, identity.ManagedFileName)
            {
                ReviewedPublisherSha256 = identity.LocalSha256,
                ReviewedPublisherSizeBytes = identity.SizeBytes
            };

        CandidateUtilityComparisonRequest chosen = SelectReviewed(challenger);
        chosen = scenario switch
        {
            "unbound-desktop" => new(challenger.CandidateKey, challenger.ManagedFileName),
            "previous-digest" => chosen with { ReviewedPublisherSha256 = new string(challenger.LocalSha256[0] == '0' ? '1' : '0', 64) },
            "previous-length" => chosen with { ReviewedPublisherSizeBytes = challenger.SizeBytes + 1 },
            _ => chosen
        };
        var selection = new List<CandidateUtilityComparisonRequest> { chosen };
        if (second is not null) selection.Add(SelectReviewed(second));
        CandidateTrendingShortlist? trending = scenario.StartsWith("trending-", StringComparison.Ordinal)
            ? new(scenario switch
            {
                "trending-expired" => Now.AddHours(-24).AddTicks(-1),
                "trending-expired-at-verification" => Now.AddHours(-24),
                "trending-future" => Now.AddTicks(1),
                _ => Now
            }, [new(challenger.CandidateKey, challenger.RepoId, challenger.Revision,
                challenger.RepoFilePath, scenario == "trending-digest-changed"
                    ? new string(challenger.LocalSha256[0] == '0' ? '1' : '0', 64) : challenger.LocalSha256,
                challenger.SizeBytes + (scenario == "trending-size-changed" ? 1 : 0), "MIT", null, null, "null", null)])
            : null;
        void RecordNewPerformanceAttempt()
        {
            CandidatePerformanceEvidence newer = PerformanceWithDecode(challenger, 105);
            newer.Environment = performance;
            newer.RecordedUtc = Now;
            newer.Completed = false;
            newer.ExecutionStatus = "Failed";
            _store.AddPerformance(newer);
        }

        if (scenario == "initial-non-utc")
            _observationClock = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
        if (scenario == "final-clock-new-attempt")
        {
            int clockReads = 0;
            _readObservationClock = () =>
            {
                if (++clockReads == 2) RecordNewPerformanceAttempt();
                return Now;
            };
        }

        bool caseAliasCreated = false;
        void ObserveAnAlternateSpelling(CandidateEvidenceIdentity identity)
        {
            string path = Path.Combine(_models, identity.ManagedFileName);
            string alternate = Path.Combine(_models, identity.ManagedFileName.ToUpperInvariant());
            Assert.NotEqual(path, alternate);
            // Case-insensitive filesystems already resolve this spelling to the sole
            // original file. On a case-sensitive filesystem create two ordinary files.
            if (File.Exists(alternate)) return;
            File.Copy(path, alternate);
            caseAliasCreated = true;
        }

        if (scenario == "incumbent-case-alias") ObserveAnAlternateSpelling(incumbent);

        bool ScopeStillCurrent()
        {
            if (scenario == "final-second-case-alias") ObserveAnAlternateSpelling(second!);
            if (scenario == "single-gap-final-case-alias") ObserveAnAlternateSpelling(challenger);
            if (scenario is "final-scope-new-attempt" or "gaps-ledger-changed" or "single-gap-stale-ledger" or "diagnostic-retired-ledger")
                RecordNewPerformanceAttempt();
            if (scenario == "final-scope-launch-replaced") fence.ReplaceLaunch();
            if (scenario == "final-non-utc")
                _observationClock = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
            if (scenario == "final-profile-changed") _routingRevision++;
            if (scenario == "clock-reversed") _observationClock = Now.AddSeconds(-2);
            if (scenario == "trending-expired-at-verification") _observationClock = Now.AddTicks(1);
            return scenario is not ("scope-changed" or "gaps-scope-changed" or "single-gap-stale-review" or "diagnostic-retired-visit");
        }
        CandidateMeasuredShortlistResult result = await _service.ReadMeasuredShortlistAsync(policy,
            selection, fence, CancellationToken.None, ScopeStillCurrent, trending);
        if (scenario.EndsWith("-case-alias", StringComparison.Ordinal))
        {
            if (caseAliasCreated)
            {
                Assert.Equal(disposition, result.Disposition);
                Assert.Equal(reason, result.ReasonCode);
                Assert.Empty(result.Items);
                Assert.Null(result.ReviewCandidateKey);
                Assert.Null(result.EvidenceRecovery);
                Assert.Null(result.EvidenceRecoveryItems);
                Assert.Null(result.VerifiedUtc);
            }
            else if (singleGap)
            {
                Assert.Equal("quality_insufficient_runs", result.ReasonCode);
                Assert.NotNull(result.EvidenceRecovery);
            }
            else
            {
                Assert.Equal("ReviewOnly", result.Disposition);
                Assert.Equal(identities.Count, result.Items.Count);
            }
            return;
        }
        Assert.Equal(disposition, result.Disposition);
        Assert.Equal(reason, result.ReasonCode);
        string? expectedDiagnostic = scenario switch
        {
            "diagnostic-hardware" => "hardware_changed",
            "diagnostic-unavailable" => "host_attestation_unavailable",
            "diagnostic-runtime" => "runtime_changed",
            "diagnostic-dependencies" => "runtime_dependencies_changed",
            "diagnostic-configuration" => "launch_configuration_mismatch",
            _ => null
        };
        Assert.Equal(expectedDiagnostic, result.EnvironmentDiagnostic);
        if (expectedDiagnostic is not null)
        {
            Assert.Null(result.ReviewCandidateKey);
            Assert.Null(result.VerifiedUtc);
            Assert.Null(result.EvidenceRecovery);
            Assert.Null(result.EvidenceRecoveryChallengerKey);
            Assert.Null(result.EvidenceRecoveryItems);
            Assert.Empty(result.Items);
            var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            string serialized = JsonSerializer.Serialize(result, wire);
            Assert.DoesNotContain("hw2-sha256:", serialized);
            Assert.DoesNotContain("rtv2-sha256:", serialized);
            Assert.DoesNotContain("ld1-sha256:", serialized);
            Assert.DoesNotContain(challenger.LocalSha256, serialized);
            Assert.DoesNotContain(challenger.ManagedFileName, serialized);
            var desktop = JsonSerializer.Deserialize<PaRuX.Services.CandidateMeasuredShortlistRead>(serialized, wire)!;
            string summary = PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(desktop, selection, Now,
                false, out var leader, out bool admitted);
            Assert.DoesNotContain("tok/s", summary);
            Assert.Contains("No winner", summary);
            Assert.DoesNotContain("The comparison conditions do not match or have changed.", summary);
            Assert.Null(leader);
            Assert.False(admitted);
        }
        if (result.Items.Count == 0 || scenario == "noncanonical-runtime-tag")
            Assert.Null(result.HistoricalRuntime);
        else
            Assert.Equal(new CandidateMeasuredRuntime("text-cuda", 12345), result.HistoricalRuntime);
        if (scenario == "quality-and-performance-gaps")
        {
            Assert.Null(result.ReviewCandidateKey);
            Assert.Null(result.EvidenceRecovery);
            Assert.Null(result.EvidenceRecoveryChallengerKey);
            Assert.Empty(result.Items);
            Assert.Equal(new DateTimeOffset(Now), result.VerifiedUtc);
            CandidateShortlistEvidenceGap[] gaps =
            [
                new(challenger.CandidateKey, CandidateUtilityReviewedPublisherPin.FromRequest(chosen)!,
                    "quality_insufficient_runs", new("challenger", "fresh_quality_runs")),
                new(second!.CandidateKey, CandidateUtilityReviewedPublisherPin.FromRequest(selection[1])!,
                    "performance_evidence_incomplete_or_incomparable", new("challenger", "completed_performance"))
            ];
            Assert.Equal(gaps, result.EvidenceRecoveryItems);
            var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var desktop = JsonSerializer.Deserialize<PaRuX.Services.CandidateMeasuredShortlistRead>(JsonSerializer.Serialize(result, wire), wire)!;
            string report = PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(desktop, selection, Now, false);
            Assert.Contains(challenger.ManagedFileName + " still needs matching fresh-process quality runs", report);
            Assert.Contains(second.ManagedFileName + " has no complete comparable performance result", report);
            Assert.DoesNotContain("tok/s", report);
            return;
        }
        Assert.Null(result.EvidenceRecoveryItems);
        if (scenario is "winner" or "matched-latency-varied" or "noncanonical-runtime-tag" or "tie" or "complete-cohort" or "same-cache-fraction" or "trending-match" or "latency-miss" or "stable-adapter"
            or "ledger-await-other-candidate" or "ledger-await-other-device")
        {
            Assert.Equal(identities.Count, result.Items.Count);
            Assert.Equal(new DateTimeOffset(Now), result.VerifiedUtc);
            Assert.Null(Assert.Single(result.Items, row => row.Reference).ReviewedPublisherPin);
            foreach (CandidateUtilityComparisonRequest expected in selection)
                Assert.Equal(CandidateUtilityReviewedPublisherPin.FromRequest(expected),
                    Assert.Single(result.Items, row => row.CandidateKey == expected.CandidateKey).ReviewedPublisherPin);
            var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var desktop = Assert.IsType<PaRuX.Services.CandidateMeasuredShortlistRead>(
                JsonSerializer.Deserialize<PaRuX.Services.CandidateMeasuredShortlistRead>(JsonSerializer.Serialize(result, wire), wire));
            string summary = PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(desktop, selection, Now, italian: false);
            Assert.Contains("tok/s", summary);
            Assert.All(result.Items, row =>
            {
                var history = Assert.IsType<CandidateMatchedLatency>(row.MatchedLatency);
                Assert.Equal(CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadRepetitions,
                    history.Repetitions);
                bool mainChallenger = row.CandidateKey == challenger.CandidateKey;
                bool varied = mainChallenger && scenario == "matched-latency-varied";
                Assert.Equal(varied ? 235.0 / 3.0 : mainChallenger ? 80.0 : 90.0,
                    history.MeanTimeToFirstTokenMilliseconds, 6);
                Assert.Equal(varied ? 1165.0 / 3.0 : mainChallenger && scenario != "latency-miss" ? 400.0 : 450.0,
                    history.MeanCompletionMilliseconds, 6);
            });
            Assert.Contains(scenario == "matched-latency-varied"
                ? "mean first token: 78.33 ms, mean completion: 388.33 ms"
                : "mean first token: 80 ms, mean completion: " +
                    (scenario == "latency-miss" ? "450 ms" : "400 ms"), summary);
            Assert.Contains("mean first token: 90 ms, mean completion: 450 ms", summary);
            Assert.Contains("not a live response-time test", summary);
            if (scenario == "noncanonical-runtime-tag") Assert.DoesNotContain("Runtime recorded", summary);
            else Assert.Contains("Runtime recorded in the text tests: CUDA b12345. This does not verify active runtime compatibility, offload, or Vision support.", summary);
            var older = desktop with { Items = desktop.Items!.Select(row => row with { ReviewedPublisherPin = null }).ToArray() };
            Assert.DoesNotContain("tok/s", PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(
                older, selection, Now, italian: false));
            if (scenario == "latency-miss")
                Assert.Contains("response-completion margin not met", PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(
                    desktop, selection, Now, italian: false));
            if (scenario is not ("tie" or "latency-miss")) Assert.Equal(challenger.CandidateKey, result.ReviewCandidateKey);
            else Assert.Null(result.ReviewCandidateKey);
        }
        else
        {
            Assert.Null(result.ReviewCandidateKey);
            Assert.Empty(result.Items);
            Assert.Null(result.VerifiedUtc);
            string? affected = scenario switch
            {
                "missing-row" or "quality-challenger" => "challenger",
                "quality-incumbent" or "shared-incumbent-gap" => "incumbent",
                "quality-both" => "both",
                _ => null
            };
            Assert.Equal(affected is null ? null : new CandidateComparisonEvidenceRecovery(affected, "fresh_quality_runs"),
                result.EvidenceRecovery);
            Assert.Equal(scenario == "missing-row" ? second!.CandidateKey :
                affected is "challenger" or "both" ? challenger.CandidateKey : null,
                result.EvidenceRecoveryChallengerKey);
            if (scenario is "quality-retention-limit" or "performance-retention-limit"
                or "quality-byte-retention" or "performance-byte-retention")
            {
                var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var desktop = JsonSerializer.Deserialize<PaRuX.Services.CandidateMeasuredShortlistRead>(JsonSerializer.Serialize(result, wire), wire)!;
                string english = PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(desktop, selection, Now, italian: false);
                string italian = PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(desktop, selection, Now, italian: true);
                Assert.Contains("retention limit", english);
                Assert.Contains("limite di conservazione", italian);
                Assert.DoesNotContain("tok/s", english);
            }
            if (affected is not null)
            {
                var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var desktop = Assert.IsType<PaRuX.Services.CandidateMeasuredShortlistRead>(
                    JsonSerializer.Deserialize<PaRuX.Services.CandidateMeasuredShortlistRead>(JsonSerializer.Serialize(result, wire), wire));
                string guidance = PaRuX.Services.ModelDiscoverPolicy.MeasuredShortlistText(desktop, selection, Now, italian: false);
                Assert.Contains("fresh-process quality runs", guidance);
                Assert.DoesNotContain("tok/s", guidance);
                if (affected is "challenger" or "both")
                    Assert.Contains(scenario == "missing-row" ? second!.ManagedFileName : challenger.ManagedFileName, guidance);
            }
        }
    }

    [Theory]
    [InlineData("future-quality")]
    [InlineData("future-performance")]
    [InlineData("clock-rollback")]
    [InlineData("unspecified-clock")]
    [InlineData("commit-rollback")]
    [InlineData("unrelated-future")]
    [InlineData("old-valid")]
    public async Task Promotion_proof_uses_only_exact_records_that_exist_at_each_utc_observation(string scenario)
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        if (scenario == "future-quality")
        {
            CandidateQualityEvidence future = GeneralChatQuality(challenger);
            future.RecordedUtc = Now.AddSeconds(1);
            _store.AddQuality(future);
        }
        if (scenario is "future-performance" or "unrelated-future")
        {
            CandidatePerformanceEvidence future = PerformanceWithDecode(challenger, 105);
            future.RecordedUtc = Now.AddSeconds(1);
            if (scenario == "unrelated-future") future.Environment = PerformanceEnvironment("other-gpu");
            _store.AddPerformance(future);
        }
        if (scenario == "unspecified-clock") _observationClock = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
        if (scenario == "old-valid") _observationClock = Now.AddDays(40);

        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read =>
            {
                if (read == 4 && scenario == "clock-rollback") _observationClock = Now.AddMinutes(-3);
            }
        };
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateUtilityProofResult result = await _service.CreateActiveReferenceProofAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, GeneralChatEnvironment(), PerformanceEnvironment(),
            source, Fence(), CancellationToken.None);

        if (scenario is "future-quality" or "future-performance" or "clock-rollback" or "unspecified-clock")
        {
            Assert.Null(result.Proof);
            Assert.Equal("proof_evidence_time_inconsistent", result.Comparison.ReasonCode);
            return;
        }
        CandidateUtilityComparisonProof proof = Assert.IsType<CandidateUtilityComparisonProof>(result.Proof);
        Assert.True(_service.IsProofSnapshotCurrent(proof, policy));
        if (scenario == "commit-rollback")
        {
            _observationClock = Now.AddMinutes(-3);
            Assert.False(_service.IsProofSnapshotCurrent(proof, policy));
        }
    }

    [Fact]
    public async Task General_chat_active_comparison_proof_binds_exact_scope_and_rechecks_fresh_evidence()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();

        CandidateUtilityProofResult result = await _service.CreateActiveReferenceProofAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, quality, performance, source, Fence(),
            CancellationToken.None);

        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin,
            result.Comparison.Disposition);
        CandidateUtilityComparisonProof proof = Assert.IsType<CandidateUtilityComparisonProof>(result.Proof);
        Assert.Equal(challenger.CandidateKey, proof.Challenger.Identity.CandidateKey);
        Assert.Equal(incumbent.CandidateKey, proof.Incumbent.Identity.CandidateKey);
        Assert.Equal(challenger.LocalSha256, proof.Challenger.Identity.LocalSha256);
        Assert.Equal(CandidateGeneralChatQualitySuite.Sha256, proof.QualitySuiteSha256);
        Assert.Equal(CandidateGeneralChatQualitySuite.ProfileSha256, proof.QualityProfileSha256);
        Assert.Equal(CandidateTextPerformanceWorkload.Sha256, proof.PerformanceWorkloadSha256);
        Assert.Equal(CandidateGeneralChatQualitySuite.WorkloadFingerprint,
            proof.QualityEnvironment.WorkloadFingerprint);
        Assert.Equal(5, proof.Challenger.QualityInvocationIds.Length);
        Assert.Equal(5, proof.Incumbent.QualityInvocationIds.Length);
        Assert.Equal(5, proof.Challenger.QualityInvocationIds.Distinct().Count());
        Assert.Equal(64, proof.Challenger.CompleteQualityCohortSha256.Length);
        Assert.Equal(64, proof.Challenger.PerformanceRecordSha256.Length);
        Assert.Equal(64, proof.ProofSha256.Length);
        Assert.True(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));

        Assert.False(await _service.RecheckActiveReferenceProofAsync(
            proof with { PolicySha256 = new string('a', 64) }, policy, quality,
            performance, source, Fence(), CancellationToken.None));
        policy.MinimumCompletionLatencyMarginBasisPoints = 1000;
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));
        policy.MinimumCompletionLatencyMarginBasisPoints = 500;
        CandidateEvaluationEnvironment wrongWorkload = Environment();
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, wrongWorkload,
            performance, source, Fence(), CancellationToken.None));
        File.WriteAllText(Path.Combine(_models, challenger.ManagedFileName), "changed model bytes");
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));
    }

    [Fact]
    public async Task General_chat_proof_requires_live_fence_same_planned_challenger_launch_and_unchanged_host()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        async Task<CandidateUtilityProofResult> Prove(FakeLaunchFence fence) => await _service.CreateActiveReferenceProofAsync(
            policy, challenger.CandidateKey, challenger.ManagedFileName, quality, performance, source, fence,
            CancellationToken.None);

        FakeLaunchFence noFence = Fence();
        noFence.LiveConfiguration = null;
        Assert.Equal("incumbent_actual_launch_unavailable", (await Prove(noFence)).Comparison.ReasonCode);

        FakeLaunchFence otherLive = Fence();
        otherLive.LiveConfiguration = "ld1-sha256:" + new string('d', 64);
        Assert.Equal("incumbent_launch_configuration_mismatch", (await Prove(otherLive)).Comparison.ReasonCode);

        FakeLaunchFence otherPlan = Fence();
        otherPlan.PlannedConfiguration = "ld1-sha256:" + new string('e', 64);
        Assert.Equal("challenger_launch_configuration_mismatch", (await Prove(otherPlan)).Comparison.ReasonCode);

        FakeLaunchFence refusedPlan = Fence();
        refusedPlan.PlannedConfiguration = null;
        Assert.Equal("challenger_launch_descriptor_unknown_argument", (await Prove(refusedPlan)).Comparison.ReasonCode);

        FakeLaunchFence driver = Fence();
        driver.Host = driver.Host! with { HardwareFingerprint = "gpu-2" };
        Assert.Equal("incumbent_hardware_changed", (await Prove(driver)).Comparison.ReasonCode);

        FakeLaunchFence dependencies = Fence();
        dependencies.Host = dependencies.Host! with { BinaryFingerprint = "binary-other" };
        Assert.Equal("incumbent_runtime_dependencies_changed", (await Prove(dependencies)).Comparison.ReasonCode);

        // The live launch is replaced after the scope check but before the final snapshot: no proof.
        FakeLaunchFence replaced = Fence();
        replaced.OnRead = read => { if (read == 2) replaced.LiveConfiguration = "ld1-sha256:" + new string('c', 64); };
        CandidateUtilityProofResult raced = await Prove(replaced);
        Assert.Null(raced.Proof);
        Assert.Equal("proof_changed_during_comparison", raced.Comparison.ReasonCode);

        Assert.NotNull((await Prove(Fence())).Proof);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task General_chat_proof_refuses_missing_environment_without_consulting_the_live_runtime(
        bool missingQuality, bool missingPerformance)
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        int liveReads = 0;
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = _ => Interlocked.Increment(ref liveReads)
        };

        CandidateUtilityProofResult result = await _service.CreateActiveReferenceProofAsync(
            GeneralChatUtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName,
            missingQuality ? null : GeneralChatEnvironment(),
            missingPerformance ? null : PerformanceEnvironment(), source, Fence(), CancellationToken.None);

        Assert.Null(result.Proof);
        Assert.Equal("evaluation_launch_profile_not_actual", result.Comparison.ReasonCode);
        Assert.Equal(0, liveReads);
    }

    [Fact]
    public async Task General_chat_proof_refuses_evidence_not_measured_under_an_actual_launch_descriptor()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();

        // Historical fixed evaluator profile: never proof-eligible, even with otherwise winning evidence.
        quality.ConfigurationFingerprint = LlamaTextQualitySession.ConfigurationFingerprint;
        performance.ConfigurationFingerprint = LlamaTextQualitySession.ConfigurationFingerprint;
        CandidateUtilityProofResult fixedProfile = await _service.CreateActiveReferenceProofAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None);
        Assert.Null(fixedProfile.Proof);
        Assert.Equal("evaluation_launch_profile_not_actual", fixedProfile.Comparison.ReasonCode);

        // Quality and performance measured under two different actual launches are not one scope.
        quality.ConfigurationFingerprint = ActualLaunchConfiguration;
        performance.ConfigurationFingerprint = "ld1-sha256:" + new string('e', 64);
        CandidateUtilityProofResult split = await _service.CreateActiveReferenceProofAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None);
        Assert.Null(split.Proof);
        Assert.Equal("evaluation_launch_profile_not_actual", split.Comparison.ReasonCode);

        performance.ConfigurationFingerprint = ActualLaunchConfiguration;
        Assert.NotNull((await _service.CreateActiveReferenceProofAsync(policy, challenger.CandidateKey,
            challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None)).Proof);
    }

    [Fact]
    public async Task General_chat_proof_rejects_new_failure_or_changed_performance_record()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        CandidateUtilityComparisonProof proof = Assert.IsType<CandidateUtilityComparisonProof>(
            (await _service.CreateActiveReferenceProofAsync(policy, challenger.CandidateKey,
                challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None)).Proof);

        CandidatePerformanceEvidence newer = PerformanceWithDecode(challenger, 105);
        newer.RecordedUtc = Now.AddMinutes(4);
        _store.AddPerformance(newer);
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));

        CandidateQualityEvidence failed = GeneralChatQuality(challenger);
        failed.RecordedUtc = Now.AddMinutes(3);
        for (int index = 0; index < 4; index++) failed.Cases[index].Outcome = "fail";
        failed.PassCount = 26;
        failed.FailCount = 4;
        _store.AddQuality(failed);
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));

        // Both the new performance record and failed run change the exact ledger proof.
        Assert.NotEqual(proof.EvidenceLedgerSha256, CandidateUtilityProofDigest.Ledger(_store.Load()));
    }

    [Fact]
    public async Task General_chat_proof_digest_includes_failed_attempts_and_rejects_ambiguous_performance()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        for (int run = 0; run < 20; run++)
        {
            foreach (CandidateEvidenceIdentity identity in new[] { challenger, incumbent })
            {
                CandidateQualityEvidence attempt = GeneralChatQuality(identity);
                attempt.RecordedUtc = Now.AddSeconds(-run - 1);
                if (run == 0)
                {
                    for (int index = 0; index < 4; index++) attempt.Cases[index].Outcome = "fail";
                    attempt.PassCount = 26;
                    attempt.FailCount = 4;
                }
                _store.AddQuality(attempt);
            }
        }
        CandidatePerformanceEvidence candidatePerformance = PerformanceWithDecode(challenger, 105);
        candidatePerformance.RecordedUtc = Now.AddMinutes(-1);
        _store.AddPerformance(candidatePerformance);
        CandidatePerformanceEvidence referencePerformance = Performance(incumbent);
        referencePerformance.RecordedUtc = Now.AddMinutes(-2);
        _store.AddPerformance(referencePerformance);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        CandidateUtilityComparisonProof proof = Assert.IsType<CandidateUtilityComparisonProof>(
            (await _service.CreateActiveReferenceProofAsync(policy, challenger.CandidateKey,
                challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None)).Proof);

        CandidateQualityEvidence[] all = _store.Load().Quality
            .Where(item => item.Identity.CandidateKey == challenger.CandidateKey).ToArray();
        Assert.Equal(20, proof.Challenger.QualityInvocationIds.Length);
        Assert.Equal(CandidateUtilityProofDigest.QualityCohort(all), proof.Challenger.CompleteQualityCohortSha256);
        Assert.NotEqual(CandidateUtilityProofDigest.QualityCohort(all.Where(item => item.FailCount == 0)),
            proof.Challenger.CompleteQualityCohortSha256);

        CandidatePerformanceEvidence ambiguous = PerformanceWithDecode(challenger, 105);
        ambiguous.RecordedUtc = candidatePerformance.RecordedUtc;
        _store.AddPerformance(ambiguous);
        CandidateUtilityProofResult refused = await _service.CreateActiveReferenceProofAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, quality, performance, source, Fence(),
            CancellationToken.None);
        Assert.Null(refused.Proof);
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));
    }

    [Fact]
    public async Task General_chat_proof_refuses_smoke_scope_and_changed_active_runtime()
    {
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "model.gguf"));
        CandidateUtilityProofResult smoke = await _service.CreateActiveReferenceProofAsync(
            UtilityPolicy(), _candidate.Key, "model.gguf", Environment(), PerformanceEnvironment(),
            source, Fence(), CancellationToken.None);
        Assert.Null(smoke.Proof);
        Assert.Equal("unsupported_recommendation_scope", smoke.Comparison.ReasonCode);

        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
            { ChangeOnSecondRead = true };
        CandidateUtilityProofResult changed = await _service.CreateActiveReferenceProofAsync(
            GeneralChatUtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName,
            GeneralChatEnvironment(), PerformanceEnvironment(), source, Fence(), CancellationToken.None);
        Assert.Null(changed.Proof);
    }

    [Fact]
    public async Task General_chat_proof_recheck_rejects_still_eligible_provenance_change()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        CandidateUtilityComparisonProof proof = Assert.IsType<CandidateUtilityComparisonProof>(
            (await _service.CreateActiveReferenceProofAsync(policy, challenger.CandidateKey,
                challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None)).Proof);

        ModelDownloadProvenance changed = ModelDownloadProvenanceManifestStore.Get(_models,
            challenger.ManagedFileName)!;
        changed.MetadataObservedUtc = changed.MetadataObservedUtc!.Value.AddSeconds(-1);
        ModelDownloadProvenanceManifestStore.Upsert(_models, challenger.ManagedFileName, changed);
        Assert.NotNull(_service.TryCaptureProvenanceSnapshot(challenger.CandidateKey,
            challenger.ManagedFileName));
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));
    }

    [Fact]
    public async Task General_chat_proof_recheck_rejects_still_eligible_license_change()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();
        CandidateUtilityComparisonProof proof = Assert.IsType<CandidateUtilityComparisonProof>(
            (await _service.CreateActiveReferenceProofAsync(policy, challenger.CandidateKey,
                challenger.ManagedFileName, quality, performance, source, Fence(), CancellationToken.None)).Proof);

        _candidate.DeclaredLicense = "Apache-2.0";
        _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate>
            { _candidate, activeCandidate } });
        ModelDownloadProvenance changed = ModelDownloadProvenanceManifestStore.Get(_models,
            challenger.ManagedFileName)!;
        changed.PublisherDeclaredLicense = "Apache-2.0";
        ModelDownloadProvenanceManifestStore.Upsert(_models, challenger.ManagedFileName, changed);
        Assert.NotNull(_service.TryCaptureProvenanceSnapshot(challenger.CandidateKey,
            challenger.ManagedFileName));
        Assert.False(await _service.RecheckActiveReferenceProofAsync(proof, policy, quality,
            performance, source, Fence(), CancellationToken.None));
    }

    [Fact]
    public async Task General_chat_proof_refuses_provenance_change_or_cancellation_at_final_active_read()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        CandidateUtilityPolicyDefinition policy = GeneralChatUtilityPolicy();
        CandidateEvaluationEnvironment quality = GeneralChatEnvironment();
        CandidateEvaluationEnvironment performance = PerformanceEnvironment();

        var changedSource = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read =>
            {
                if (read != 4) return;
                ModelDownloadProvenance changed = ModelDownloadProvenanceManifestStore.Get(_models,
                    challenger.ManagedFileName)!;
                changed.CompletedUtc = changed.CompletedUtc.AddSeconds(1);
                ModelDownloadProvenanceManifestStore.Upsert(_models, challenger.ManagedFileName, changed);
            }
        };
        CandidateUtilityProofResult mutated = await _service.CreateActiveReferenceProofAsync(policy,
            challenger.CandidateKey, challenger.ManagedFileName, quality, performance,
            changedSource, Fence(), CancellationToken.None);
        Assert.Null(mutated.Proof);

        using var cancellation = new CancellationTokenSource();
        var cancellingSource = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read => { if (read == 4) cancellation.Cancel(); }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.CreateActiveReferenceProofAsync(
            policy, challenger.CandidateKey, challenger.ManagedFileName, quality, performance,
            cancellingSource, Fence(), cancellation.Token));
    }

    [Fact]
    public async Task General_chat_proof_refuses_failed_evidence_appended_at_final_active_read()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read =>
            {
                if (read != 4) return;
                CandidateQualityEvidence failed = GeneralChatQuality(challenger);
                failed.RecordedUtc = Now.AddMinutes(3);
                for (int index = 0; index < 4; index++) failed.Cases[index].Outcome = "fail";
                failed.PassCount = 26;
                failed.FailCount = 4;
                _store.AddQuality(failed);
            }
        };

        CandidateUtilityProofResult result = await _service.CreateActiveReferenceProofAsync(
            GeneralChatUtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName,
            GeneralChatEnvironment(), PerformanceEnvironment(), source, Fence(), CancellationToken.None);
        Assert.Null(result.Proof);
    }

    [Fact]
    public async Task General_chat_proof_refuses_new_active_basename_collision_at_final_read()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read =>
            {
                if (read != 4) return;
                const string repoId = "org/collision";
                const string revision = "cccccccccccccccccccccccccccccccccccccccc";
                const string repoFilePath = "other/active.gguf";
                ModelDiscoveryCatalog catalog = _catalog.Load();
                catalog.Candidates.Add(new ModelDiscoveryCandidate
                {
                    RepoId = repoId,
                    Revision = revision,
                    RepoFilePath = repoFilePath,
                    Key = ModelDiscoveryIdentity.Key(repoId, revision, repoFilePath),
                    PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repoId, revision, repoFilePath),
                    FirstSeenUtc = Now,
                    LastSeenUtc = Now
                });
                _catalog.Save(catalog);
            }
        };

        CandidateUtilityProofResult result = await _service.CreateActiveReferenceProofAsync(
            GeneralChatUtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName,
            GeneralChatEnvironment(), PerformanceEnvironment(), source, Fence(), CancellationToken.None);
        Assert.Null(result.Proof);
    }

    [Fact]
    public async Task General_chat_proof_ignores_unrelated_catalog_row_and_last_seen_refresh()
    {
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        SeedGeneralChatComparisonEvidence(challenger, incumbent);
        var source = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            OnRead = read =>
            {
                if (read != 4) return;
                const string repoId = "org/unrelated";
                const string revision = "cccccccccccccccccccccccccccccccccccccccc";
                const string repoFilePath = "other/unrelated.gguf";
                ModelDiscoveryCatalog catalog = _catalog.Load();
                catalog.Candidates.Single(item => item.Key == activeCandidate.Key).LastSeenUtc = Now.AddSeconds(1);
                catalog.Candidates.Add(new ModelDiscoveryCandidate
                {
                    RepoId = repoId,
                    Revision = revision,
                    RepoFilePath = repoFilePath,
                    Key = ModelDiscoveryIdentity.Key(repoId, revision, repoFilePath),
                    PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repoId, revision, repoFilePath),
                    FirstSeenUtc = Now,
                    LastSeenUtc = Now
                });
                _catalog.Save(catalog);
            }
        };

        CandidateUtilityProofResult result = await _service.CreateActiveReferenceProofAsync(
            GeneralChatUtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName,
            GeneralChatEnvironment(), PerformanceEnvironment(), source, Fence(), CancellationToken.None);
        Assert.NotNull(result.Proof);
    }

    [Fact]
    public async Task ActiveReferenceFailsClosedForAbsentOrUnhealthyRuntimeProof()
    {
        var missing = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "model.gguf")) { Valid = false };
        Assert.Equal("active_model_proof_stale", (await CompareActive(missing)).ReasonCode);
        var unhealthy = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "model.gguf")) { Healthy = false };
        Assert.Equal("active_runtime_identity_unavailable", (await CompareActive(unhealthy)).ReasonCode);
    }

    [Fact]
    public async Task ActiveReferenceRejectsChangedBytesOutsideRootAndMissingMapping()
    {
        var changed = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "model.gguf"));
        File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-x");
        Assert.Equal("active_model_proof_stale", (await CompareActive(changed)).ReasonCode);

        var outside = new FakeActiveTextModelIdentitySource(Path.Combine(_root, "outside.gguf"));
        Assert.Equal("active_runtime_identity_unavailable", (await CompareActive(outside)).ReasonCode);

        var absent = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "absent.gguf"));
        Assert.Equal("active_candidate_mapping_missing", (await CompareActive(absent)).ReasonCode);
    }

    [Theory]
    [InlineData("weights/active.gguf")]
    [InlineData("weights/ACTIVE.GGUF")]
    public async Task ActiveReferenceRejectsAmbiguousMappingAndRuntimeChangeAfterComparison(string conflictingFile)
    {
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        ModelDiscoveryCandidate duplicate = new()
        {
            Provider = activeCandidate.Provider, ProviderAdapterVersion = activeCandidate.ProviderAdapterVersion,
            RepoId = "org/other", Revision = new string('c', 40), RepoFilePath = conflictingFile,
            Key = ModelDiscoveryIdentity.Key("org/other", new string('c', 40), conflictingFile),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl("org/other", new string('c', 40), conflictingFile),
            FirstSeenUtc = Now, LastSeenUtc = Now
        };
        ModelDiscoveryCatalog catalog = _catalog.Load();
        catalog.Candidates.Add(duplicate);
        _catalog.Save(catalog);
        var ambiguous = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"));
        Assert.Equal("active_candidate_mapping_ambiguous", (await CompareActive(ambiguous)).ReasonCode);
        Assert.Null(_service.TryCaptureDecodeReferenceIdentity(Path.Combine(_models, "active.gguf")));

        // Restore a single exact active mapping and mutate runtime identity after the evidence comparison.
        catalog.Candidates.Remove(duplicate);
        _catalog.Save(catalog);
        CandidateEvidenceIdentity candidate = (await Snapshot())!;
        CandidateEvidenceIdentity active = (await _service.TryCaptureSnapshotAsync(activeCandidate.Key,
            "active.gguf", CancellationToken.None))!;
        SeedComparisonEvidence(candidate, active);
        var changedRuntime = new FakeActiveTextModelIdentitySource(Path.Combine(_models, "active.gguf"))
        {
            ChangeOnSecondRead = true
        };
        Assert.Equal("active_runtime_changed_during_comparison",
            (await _service.CompareCandidateToActiveReferenceCandidateAsync(UtilityPolicy(), candidate.CandidateKey,
                candidate.ManagedFileName, Environment(), PerformanceEnvironment(), changedRuntime,
                CancellationToken.None)).ReasonCode);
    }

    [Theory]
    [InlineData(true, "challenger-performance", false)]
    [InlineData(true, "incumbent-quality", false)]
    [InlineData(true, "unrelated-candidate", true)]
    [InlineData(true, "other-runtime", true)]
    [InlineData(false, "challenger-performance", false)]
    [InlineData(false, "incumbent-quality", false)]
    [InlineData(false, "unrelated-candidate", true)]
    [InlineData(false, "other-runtime", true)]
    public async Task Positive_margin_without_optional_speed_is_published_only_for_the_exact_reviewed_ledger(
        bool changeDuringSecondActiveRead, string changed, bool expectedPositive)
    {
        ModelDiscoveryCandidate activeCandidate = AddComparisonCandidate("org/active", "active.gguf");
        ModelDiscoveryCandidate unrelated = AddComparisonCandidate("org/unrelated", "unrelated.gguf");
        CandidateEvidenceIdentity challenger = (await Snapshot())!;
        CandidateEvidenceIdentity incumbent = (await _service.TryCaptureSnapshotAsync(
            activeCandidate.Key, "active.gguf", CancellationToken.None))!;
        CandidateEvidenceIdentity other = (await _service.TryCaptureSnapshotAsync(
            unrelated.Key, "unrelated.gguf", CancellationToken.None))!;
        Pin(challenger);
        Pin(incumbent);
        SeedGeneralChatComparisonEvidence(challenger, incumbent);

        void ReviseLedger()
        {
            if (changed == "challenger-performance")
            {
                var failed = Performance(challenger);
                failed.ExecutionStatus = "Failed";
                failed.Completed = false;
                _store.AddPerformance(failed);
            }
            else
            {
                var attempt = GeneralChatQuality(changed == "unrelated-candidate" ? other : incumbent);
                if (changed == "other-runtime")
                    attempt.Environment = GeneralChatEnvironment();
                if (changed == "other-runtime") attempt.Environment!.RuntimeFingerprint = "text-cuda:b99999";
                attempt.RecordedUtc = Now;
                attempt.Cases[0].Outcome = "fail";
                attempt.PassCount--;
                attempt.FailCount++;
                _store.AddQuality(attempt);
            }
        }

        string path = Path.Combine(_models, incumbent.ManagedFileName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lastActiveReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishActiveRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FakeActiveTextModelIdentitySource(path)
        {
            BeforeReturning = async (count, ct) =>
            {
                if (count != 2 || !changeDuringSecondActiveRead) return;
                lastActiveReadEntered.TrySetResult();
                await finishActiveRead.Task.WaitAsync(ct);
            }
        };
        Task<CandidateUtilityComparisonResult> comparison = _service.CompareCandidateToActiveReferenceCandidateAsync(
            GeneralChatUtilityPolicy(), challenger.CandidateKey, challenger.ManagedFileName,
            GeneralChatEnvironment(), PerformanceEnvironment(), source, timeout.Token,
            expectedDecodeReferencePath: path, expectedDecodeReference: incumbent,
            reviewedPublisherPin: new(challenger.LocalSha256, challenger.SizeBytes));
        if (changeDuringSecondActiveRead)
        {
            await lastActiveReadEntered.Task.WaitAsync(timeout.Token);
            Assert.False(comparison.IsCompleted);
            ReviseLedger();
            finishActiveRead.TrySetResult();
        }
        CandidateUtilityComparisonResult result = await comparison.WaitAsync(timeout.Token);
        Assert.Null(result.DecodeSpeed);
        if (changeDuringSecondActiveRead)
        {
            Assert.Equal(expectedPositive ? CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
                : CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
            if (!expectedPositive) Assert.Equal("comparison_evidence_changed_during_comparison", result.ReasonCode);
            return;
        }

        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
        var completeRecalibration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CandidateUtilityComparisonResponse> publication = PublishAfterRecalibrationAsync();
        Assert.False(publication.IsCompleted);
        ReviseLedger();
        completeRecalibration.TrySetResult();
        CandidateUtilityComparisonResponse final = await publication.WaitAsync(timeout.Token);
        Assert.Equal(expectedPositive ? "CandidateMeetsReferenceMargin" : "NoWinner", final.Disposition);
        if (!expectedPositive) Assert.Equal("comparison_evidence_changed_during_comparison", final.ReasonCode);
        Assert.Null(final.DecodeSpeed);
        Assert.False(final.PromotionPerformed || final.IsRecommendation || final.RoutingChanged);
        return;

        async Task<CandidateUtilityComparisonResponse> PublishAfterRecalibrationAsync()
        {
            await completeRecalibration.Task.WaitAsync(timeout.Token);
            var launch = new TextLaunchBinding(
                new ExpectedPeerIdentity(8, 10, Path.Combine(_root, "fixture-runtime")),
                TextLaunchDescriptor.Create("text-cuda", ["--model", path, "--ctx-size", "4096"],
                    new Dictionary<string, string>()).Descriptor!);
            var response = new CandidateUtilityComparisonResponse(result.Disposition.ToString(), result.ReasonCode,
                "general_chat", true, false, false, false, "requires_human_review");
            CandidateProofIdentity reference = CandidateProofIdentity.From(incumbent);
            return CandidatePairPositivePublication.AtPublication(response, new(launch, 3, () => false),
                reference, result.VerifiedActiveReference, path, launch.Descriptor!.Fingerprint,
                () => launch, () => 3, () => false, () => true, () => true, () => true, match => match == reference,
                () => _service.IsCurrentPositiveComparisonEvidence(result, timeout.Token), source, timeout.Token);
        }

        void Pin(CandidateEvidenceIdentity identity)
        {
            ModelDiscoveryCatalog catalog = _catalog.Load();
            ModelDiscoveryCandidate item = catalog.Candidates.Single(candidate => candidate.Key == identity.CandidateKey);
            item.DeclaredSha256 = identity.LocalSha256;
            item.DeclaredSizeBytes = identity.SizeBytes;
            _catalog.Save(catalog);
            ModelDownloadProvenance provenance = ModelDownloadProvenanceManifestStore.Get(_models, identity.ManagedFileName)!;
            provenance.ExpectedSha256 = identity.LocalSha256;
            provenance.IntegrityStatus = "verified";
            provenance.FileLastWriteUtc = File.GetLastWriteTimeUtc(Path.Combine(_models, identity.ManagedFileName));
            ModelDownloadProvenanceManifestStore.Upsert(_models, identity.ManagedFileName, provenance);
        }
    }

    private async Task<CandidateUtilityComparisonResult> CompareActive(FakeActiveTextModelIdentitySource source) =>
        await _service.CompareCandidateToActiveReferenceCandidateAsync(UtilityPolicy(), _candidate.Key,
            "model.gguf", Environment(), PerformanceEnvironment(), source, CancellationToken.None);

    private void SeedComparisonEvidence(CandidateEvidenceIdentity candidate, CandidateEvidenceIdentity reference)
    {
        for (int run = 0; run < 3; run++)
        {
            CandidateQualityEvidence cq = Quality(candidate); cq.RecordedUtc = Now.AddSeconds(run); _store.AddQuality(cq);
            CandidateQualityEvidence rq = Quality(reference); rq.RecordedUtc = Now.AddSeconds(run); _store.AddQuality(rq);
        }
        CandidatePerformanceEvidence cp = PerformanceWithDecode(candidate, 105); cp.RecordedUtc = Now.AddMinutes(1);
        CandidatePerformanceEvidence rp = Performance(reference); rp.RecordedUtc = Now.AddMinutes(2);
        _store.AddPerformance(cp); _store.AddPerformance(rp);
    }

    private void SeedGeneralChatComparisonEvidence(CandidateEvidenceIdentity candidate,
        CandidateEvidenceIdentity reference)
    {
        for (int run = 0; run < 5; run++)
        {
            CandidateQualityEvidence cq = GeneralChatQuality(candidate);
            cq.RecordedUtc = Now.AddSeconds(-run - 1);
            _store.AddQuality(cq);
            CandidateQualityEvidence rq = GeneralChatQuality(reference);
            rq.RecordedUtc = Now.AddSeconds(-run - 1);
            _store.AddQuality(rq);
        }
        CandidatePerformanceEvidence cp = PerformanceWithDecode(candidate, 105);
        cp.RecordedUtc = Now.AddMinutes(-1);
        CandidatePerformanceEvidence rp = Performance(reference);
        rp.RecordedUtc = Now.AddMinutes(-2);
        _store.AddPerformance(cp);
        _store.AddPerformance(rp);
    }

    private static CandidateEvaluationEnvironment GeneralChatEnvironment()
    {
        CandidateEvaluationEnvironment environment = Environment();
        environment.WorkloadFingerprint = CandidateGeneralChatQualitySuite.WorkloadFingerprint;
        return environment;
    }

    private static CandidateUtilityPolicyDefinition GeneralChatUtilityPolicy()
    {
        CandidateUtilityPolicyDefinition policy = UtilityPolicy();
        policy.PolicyId = "parux.utility.chat-general.test";
        policy.Capability = CandidateGeneralChatQualitySuite.Capability;
        policy.QualitySuiteId = CandidateGeneralChatQualitySuite.Id;
        policy.QualitySuiteVersion = CandidateGeneralChatQualitySuite.Version;
        policy.QualityEvidenceProfileId = CandidateGeneralChatQualitySuite.ProfileId;
        policy.QualityEvidenceProfileVersion = CandidateGeneralChatQualitySuite.ProfileVersion;
        policy.QualityEvidenceProfileSha256 = CandidateGeneralChatQualitySuite.ProfileSha256;
        policy.MinimumQualityPassRateBasisPoints = 9000;
        policy.MinimumQualityReliabilityBasisPoints = 9500;
        policy.MinimumQualityRunCount = 5;
        return policy;
    }

    private sealed class FakeActiveTextModelIdentitySource(string path) : IActiveTextModelIdentitySource
    {
        private int _reads;
        public bool Healthy { get; set; } = true;
        public bool Valid { get; set; } = true;
        public bool ChangeOnSecondRead { get; set; }
        public Action<int>? OnRead { get; set; }
        public Func<int, CancellationToken, Task>? BeforeReturning { get; init; }
        public async Task<(bool Healthy, string? ActivePath)> ReadAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            _reads++;
            OnRead?.Invoke(_reads);
            if (BeforeReturning is not null) await BeforeReturning(_reads, cancellationToken);
            return (Healthy, ChangeOnSecondRead && _reads > 1 ? Path.Combine(Path.GetTempPath(), "changed.gguf") : path);
        }
        public bool IsSameLiveModel(string activePath, string expectedSha256, bool healthy) => Valid && healthy
            && expectedSha256 == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                Path.GetFileName(activePath) == "active.gguf" ? "comparison payload for active.gguf" : "payload-1")))
                .ToLowerInvariant();
    }

    [Theory]
    [InlineData("quality")]
    [InlineData("performance")]
    public async Task PersistedOrderCannotMakeOlderPassingEvidenceWinOverNewerFailure(string evidenceKind)
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence olderQuality = Quality(identity);
        olderQuality.RecordedUtc = Now.AddMinutes(-2);
        CandidatePerformanceEvidence olderPerformance = Performance(identity);
        olderPerformance.RecordedUtc = Now.AddMinutes(-2);
        _store.AddQuality(olderQuality);
        _store.AddPerformance(olderPerformance);

        CandidateQualityEvidence newerFailure = Quality(identity);
        newerFailure.RecordedUtc = Now.AddMinutes(-1);
        newerFailure.Cases[0].Outcome = "fail";
        newerFailure.PassCount--;
        newerFailure.FailCount = 1;
        CandidatePerformanceEvidence newerIncomplete = Performance(identity);
        newerIncomplete.RecordedUtc = Now.AddMinutes(-1);
        newerIncomplete.Completed = false;
        newerIncomplete.ExecutionStatus = "Failed";
        if (evidenceKind == "quality") _store.AddQuality(newerFailure);
        else _store.AddPerformance(newerIncomplete);

        CandidateEvidenceLedger ledger = _store.Load();
        ledger.Quality = ledger.Quality.OrderBy(item => item.RecordedUtc).ToList();
        ledger.Performance = ledger.Performance.OrderBy(item => item.RecordedUtc).ToList();
        File.WriteAllText(Path.Combine(_state, CandidateEvidenceStore.FileName),
            JsonSerializer.Serialize(ledger, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task ConflictingNewestTimestampFailsClosed()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence passing = Quality(identity);
        CandidateQualityEvidence failing = Quality(identity);
        failing.Cases[0].Outcome = "fail";
        failing.PassCount--;
        failing.FailCount = 1;
        _store.AddQuality(passing);
        _store.AddQuality(failing);
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));

        CandidateEvidenceLedger ledger = _store.Load();
        ledger.Quality = ledger.Quality.OrderBy(item => item.FailCount).ToList();
        File.WriteAllText(Path.Combine(_state, CandidateEvidenceStore.FileName),
            JsonSerializer.Serialize(ledger, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task SameSizeByteChangeAfterSnapshotBlocksCommitAndAfterCommitBlocksEligibility()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-2");
        Assert.False(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        Assert.Null(await Snapshot());
        File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-1");
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-2");
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task ChangedCandidateIdentityEnvironmentAndSuiteAreIneligible()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        Assert.True(await _service.TryCommitQualityAsync(Quality(identity), CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(Performance(identity), CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility(environment: Environment("new-driver")));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await _service.CheckEligibilityAsync(
            _candidate.Key, "model.gguf", CandidateTextQualitySuite.Capability, CandidateTextQualitySuite.Id, 2, SuiteHash,
            StoredQuality(), StoredPerformance(), CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await _service.CheckEligibilityAsync(
            new string('f', 64), "model.gguf", CandidateTextQualitySuite.Capability, CandidateTextQualitySuite.Id, 1, SuiteHash,
            StoredQuality(), StoredPerformance(), CancellationToken.None));
        _candidate.Disposition = "stale";
        _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { _candidate } });
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task MismatchedRevisionPathAndDigestOrLegacyProvenanceCannotBind()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence wrong = Quality(identity);
        wrong.Identity.LocalSha256 = new string('c', 64);
        Assert.False(await _service.TryCommitQualityAsync(wrong, CancellationToken.None));
        WriteProvenance(revision: new string('d', 40));
        Assert.Null(await Snapshot());
        WriteProvenance(path: "other/model.gguf");
        Assert.Null(await Snapshot());
        WriteProvenance(legacy: true);
        Assert.Null(await Snapshot());
    }

    [Fact]
    public void Candidate_evidence_requires_current_revision_license_and_persisted_review_state()
    {
        Assert.NotNull(_service.TryCaptureProvenanceSnapshot(_candidate.Key, "model.gguf", out string? initialRejection));
        Assert.Null(initialRejection);

        _candidate.DeclaredLicense = "custom-research-only";
        _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { _candidate } });
        Assert.Null(_service.TryCaptureProvenanceSnapshot(_candidate.Key, "model.gguf", out string? changedRejection));
        Assert.Equal("LicenseMetadataChanged", changedRejection);

        _candidate.DeclaredLicense = "MIT";
        _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { _candidate } });
        WriteProvenance(missingLicenseEvidence: true);
        Assert.Null(_service.TryCaptureProvenanceSnapshot(_candidate.Key, "model.gguf", out string? missingRejection));
        Assert.Equal("LicenseEvidenceMissing", missingRejection);
    }

    [Fact]
    public async Task MissingProvenanceAndUnsafeManagedPathCannotBind()
    {
        Assert.Null(await _service.TryCaptureSnapshotAsync(_candidate.Key, "..\\escape.gguf", CancellationToken.None));
        Assert.True(ModelDownloadProvenanceManifestStore.Remove(_models, "model.gguf"));
        Assert.Null(await Snapshot());
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await Eligibility());
    }

    [Fact]
    public async Task MalformedLedgerFailsClosedWithoutOverwrite()
    {
        CandidateEvidenceIdentity identity = (await Snapshot())!;
        CandidateQualityEvidence quality = Quality(identity);
        CandidatePerformanceEvidence performance = Performance(identity);
        Assert.True(await _service.TryCommitQualityAsync(quality, CancellationToken.None));
        Assert.True(await _service.TryCommitPerformanceAsync(performance, CancellationToken.None));
        Assert.Equal(CandidateEligibilityOutcome.EligibleForFurtherReview, await ExactEligibility(quality, performance));

        string path = Path.Combine(_state, CandidateEvidenceStore.FileName);
        byte[] malformed = Encoding.UTF8.GetBytes("{broken");
        File.WriteAllBytes(path, malformed);
        Assert.Equal(CandidateEligibilityOutcome.Ineligible, await ExactEligibility(quality, performance));
        Assert.Equal(malformed, File.ReadAllBytes(path));
        Assert.Throws<InvalidDataException>(() => _store.AddQuality(Quality(identity)));
        Assert.Equal(malformed, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Same_size_byte_swap_with_preserved_timestamp_is_not_trusted_at_the_evidence_consumer()
    {
        string path = Path.Combine(_models, "model.gguf");
        Assert.NotNull(await Snapshot());
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "payload-2"); // same length as "payload-1"
        File.SetLastWriteTimeUtc(path, stamp);
        // Provenance metadata (size + timestamp) still matches, but the consumer re-hashes the bytes.
        Assert.Null(await Snapshot());
    }

    private Task<CandidateEvidenceIdentity?> Snapshot() => _service.TryCaptureSnapshotAsync(
        _candidate.Key, "model.gguf", CancellationToken.None);

    private CandidateQualityEvidence? StoredQuality() =>
        _store.Load().Quality.OrderByDescending(row => row.RecordedUtc).FirstOrDefault();

    private CandidatePerformanceEvidence? StoredPerformance() =>
        _store.Load().Performance.OrderByDescending(row => row.RecordedUtc).FirstOrDefault();

    private Task<string> Eligibility(CandidateEvidenceService? service = null,
        CandidateEvaluationEnvironment? environment = null)
    {
        CandidateQualityEvidence? quality = StoredQuality();
        if (quality is not null && environment is not null) quality.Environment = environment;
        return ExactEligibility(quality, StoredPerformance(), service: service);
    }

    private Task<string> ExactEligibility(CandidateQualityEvidence? quality, CandidatePerformanceEvidence? performance,
        CancellationToken token = default, CandidateEvidenceService? service = null) =>
        (service ?? _service).CheckEligibilityAsync(_candidate.Key, "model.gguf",
            CandidateTextQualitySuite.Capability, CandidateTextQualitySuite.Id,
            CandidateTextQualitySuite.Version, SuiteHash, quality, performance, token);

    internal static CandidateQualityEvidence Quality(CandidateEvidenceIdentity identity) => new()
    {
        RecordVersion = 3, InvocationId = Guid.NewGuid().ToString("N"),
        Identity = identity, Capability = CandidateTextQualitySuite.Capability,
        SuiteId = CandidateTextQualitySuite.Id, SuiteVersion = CandidateTextQualitySuite.Version,
        SuiteSha256 = SuiteHash, QualityProfileId = CandidateTextQualitySuite.ProfileId,
        QualityProfileVersion = CandidateTextQualitySuite.ProfileVersion,
        QualityProfileSha256 = CandidateTextQualitySuite.ProfileSha256,
        Environment = Environment(), ExecutionStatus = "Completed",
        ExpectedCaseCount = CandidateTextQualitySuite.Cases.Count,
        PassCount = CandidateTextQualitySuite.Cases.Count, Completed = true,
        Cases = CandidateTextQualitySuite.Cases.Select(c => new CandidateQualityCaseResult
            { CaseId = c.Id, Outcome = "pass", Critical = c.Critical, FinishReason = "stop" }).ToList(),
        RecordedUtc = Now
    };

    internal static CandidateQualityEvidence GeneralChatQuality(CandidateEvidenceIdentity identity,
        bool historicalV1 = false)
    {
        CandidateEvaluationProfileDefinition profile = CandidateEvaluationProfileCatalog.GeneralChat;
        var environment = Environment();
        if (historicalV1)
            environment.WorkloadFingerprint = "quality-workload-sha256:ca7ee8a13fa3fe854f571f32f9b1aa9dc56b69c3abaf38e2bc6fcddb804734e9";
        else
            environment.WorkloadFingerprint = profile.QualityWorkloadFingerprint;
        return new CandidateQualityEvidence
        {
            RecordVersion = 3, InvocationId = Guid.NewGuid().ToString("N"), Identity = identity,
            Capability = profile.Capability, SuiteId = profile.QualitySuiteId,
            SuiteVersion = historicalV1 ? 1 : profile.QualitySuiteVersion,
            SuiteSha256 = historicalV1
                ? "46112438167d7ffb202af89db8c12aea2c66c9c9c36cb903921822555dc613a4"
                : profile.QualitySuiteSha256,
            QualityProfileId = profile.QualityProfileId, QualityProfileVersion = profile.QualityProfileVersion,
            QualityProfileSha256 = profile.QualityProfileSha256, Environment = environment,
            ExecutionStatus = "Completed", ExpectedCaseCount = profile.QualityExpectedCaseCount,
            PassCount = profile.QualityExpectedCaseCount, Completed = true,
            Cases = profile.QualityCases.Select(item => new CandidateQualityCaseResult
            {
                CaseId = item.Id, Outcome = "pass", Critical = item.Critical, FinishReason = "stop"
            }).ToList(),
            RecordedUtc = Now
        };
    }

    internal static CandidatePerformanceEvidence Performance(CandidateEvidenceIdentity identity) => new()
    {
        RecordVersion = 3, Identity = identity, Capability = CandidateTextQualitySuite.Capability,
        Environment = PerformanceEnvironment(), WorkloadId = CandidateTextPerformanceWorkload.Id,
        WorkloadVersion = CandidateTextPerformanceWorkload.Version,
        WorkloadSha256 = CandidateTextPerformanceWorkload.Sha256,
        ExecutionStatus = "Completed", ExpectedRepetitions = CandidateTextPerformanceWorkload.Repetitions,
        Completed = true, Repetitions = 3, TokenCount = 90,
        Samples = Enumerable.Range(1, 3).Select(i => new CandidatePerformanceSample
        {
            Repetition = i, Outcome = "pass", FinishReason = "stop", PromptTokens = 20,
            PromptMilliseconds = 100, GeneratedTokens = 30, DecodeMilliseconds = 300,
            CachedPromptTokens = 0,
            CompletionMilliseconds = 450, TimeToFirstTokenMilliseconds = 90
        }).ToList(),
        Metrics = new List<CandidateMeasuredMetric>
        {
            new() { Name = "prompt_tok_per_s", Unit = "tokens/s", Value = 200 },
            new() { Name = "decode_tok_per_s", Unit = "tokens/s", Value = 100 },
            new() { Name = "completion_ms", Unit = "ms", Value = 450 },
            new() { Name = "ttft_ms", Unit = "ms", Value = 90 }
        },
        RecordedUtc = Now
    };

    private static CandidatePerformanceEvidence PerformanceWithDecode(CandidateEvidenceIdentity identity,
        double decodeTokensPerSecond)
    {
        CandidatePerformanceEvidence evidence = Performance(identity);
        double decodeMillisecondsPerSample = 1000d * evidence.TokenCount / decodeTokensPerSecond
            / evidence.Samples.Count;
        foreach (CandidatePerformanceSample sample in evidence.Samples)
            sample.DecodeMilliseconds = decodeMillisecondsPerSample;
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId)
            .Value = 1000d * evidence.TokenCount / evidence.Samples.Sum(sample => sample.DecodeMilliseconds);
        foreach (CandidatePerformanceSample sample in evidence.Samples)
        {
            sample.CompletionMilliseconds = 400;
            sample.TimeToFirstTokenMilliseconds = 80;
        }
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.CompletionMillisecondsId).Value = 400;
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId).Value = 80;
        return evidence;
    }

    private ModelDiscoveryCandidate AddComparisonCandidate(string repoId, string managedFileName)
    {
        const string revision = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        string repoFilePath = "weights/" + managedFileName;
        ModelDiscoveryCandidate candidate = new()
        {
            Provider = ModelDiscoveryIdentity.Provider,
            ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion,
            RepoId = repoId,
            Revision = revision,
            RepoFilePath = repoFilePath,
            Key = ModelDiscoveryIdentity.Key(repoId, revision, repoFilePath),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repoId, revision, repoFilePath),
            DeclaredLicense = "MIT",
            FirstSeenUtc = Now,
            LastSeenUtc = Now
        };
        ModelDiscoveryCatalog catalog = _catalog.Load();
        catalog.Candidates.Add(candidate);
        _catalog.Save(catalog);

        byte[] payload = Encoding.UTF8.GetBytes("comparison payload for " + managedFileName);
        File.WriteAllBytes(Path.Combine(_models, managedFileName), payload);
        ModelDownloadProvenanceManifestStore.Upsert(_models, managedFileName, new ModelDownloadProvenance
        {
            RepoId = repoId,
            Revision = revision,
            ModelCardUrl = "https://huggingface.co/" + repoId + "/tree/" + revision,
            RepoFilePath = repoFilePath,
            PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repoId, revision, repoFilePath),
            LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared,
            PublisherDeclaredLicense = "MIT",
            MetadataObservedUtc = Now.AddSeconds(-1),
            ComputedSha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
            IntegrityStatus = "unavailable",
            SizeBytes = payload.Length,
            FileLastWriteUtc = Now,
            CompletedUtc = Now
        });
        return candidate;
    }

    private static CandidateUtilityPolicyDefinition UtilityPolicy() => new()
    {
        PolicyId = "parux.utility.chat-smoke.fast.test",
        Capability = CandidateEvaluationScope.ChatInstructionFollowingCapability,
        QualitySuiteId = CandidateTextQualitySuite.Id,
        QualitySuiteVersion = CandidateTextQualitySuite.Version,
        QualityEvidenceProfileId = CandidateTextQualitySuite.ProfileId,
        QualityEvidenceProfileVersion = CandidateTextQualitySuite.ProfileVersion,
        QualityEvidenceProfileSha256 = CandidateTextQualitySuite.ProfileSha256,
        PerformanceWorkloadId = CandidateTextPerformanceWorkload.Id,
        PerformanceWorkloadVersion = CandidateTextPerformanceWorkload.Version,
        HardwareFingerprint = "gpu-1",
        RuntimeFingerprint = "text-cuda:runtime-v1",
        BinaryFingerprint = "binary-sha",
        ConfigurationFingerprint = ActualLaunchConfiguration,
        MinimumQualityPassRateBasisPoints = 9500,
        MinimumQualityReliabilityBasisPoints = 9500,
        QualityReliabilityEstimatorId = CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
        MinimumQualityRunCount = 3,
        PerformanceMetricId = CandidatePerformanceMetric.CompletionMillisecondsId,
        PerformanceMetricUnit = CandidatePerformanceMetric.MillisecondsUnit,
        HigherPerformanceMetricIsBetter = false,
        MinimumUtilityMarginBasisPoints = null,
        MinimumCompletionLatencyMarginBasisPoints = 500,
        TimeToFirstTokenMetricId = CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId,
        TimeToFirstTokenMetricUnit = CandidatePerformanceMetric.MillisecondsUnit,
        MinimumTimeToFirstTokenMarginBasisPoints = 500
    };

    /// <summary>Live actual-launch facts matching the fixture evidence: the active model is served by the
    /// exact ld1 launch, and any planned Candidate launch uses the same descriptor.</summary>
    private FakeLaunchFence Fence() => new(Path.Combine(_models, "active.gguf"));

    internal sealed class FakeLaunchFence : ICandidateShortlistLaunchFenceSource
    {
        private readonly string _activePath;
        internal string? LiveConfiguration = ActualLaunchConfiguration;
        internal string? PlannedConfiguration = ActualLaunchConfiguration;
        internal CandidateLaunchHost? Host = new("text-cuda", "gpu-1", "text-cuda:runtime-v1", "binary-sha");
        internal int Reads;
        internal Action<int>? OnRead;
        internal Action? OnPlan;
        internal Action<int>? OnHost;
        internal Func<int, Task>? OnHostAsync;
        private int _hostReads;
        private TextLaunchBinding? _binding;

        internal FakeLaunchFence(string activePath) => _activePath = activePath;

        internal static TextLaunchDescriptor Descriptor(string configuration, string modelPath) =>
            new(1, "text-cuda", System.Collections.Immutable.ImmutableArray<string>.Empty,
                System.Collections.Immutable.ImmutableArray<string>.Empty, configuration, modelPath);

        public TextLaunchDescriptor? ReadVerifiedFence()
        {
            OnRead?.Invoke(++Reads);
            if (LiveConfiguration is not { } configuration) return null;
            TextLaunchDescriptor descriptor = Descriptor(configuration, _activePath);
            if (_binding?.Descriptor?.Fingerprint != descriptor.Fingerprint)
                _binding = new(new ExpectedPeerIdentity(42, 1, _activePath), descriptor);
            return descriptor;
        }

        public TextLaunchBinding? ReadVerifiedLaunch() => ReadVerifiedFence() is null ? null : _binding;

        // Even a re-published equal peer and exact same descriptor cannot renew the old launch.
        internal void ReplaceLaunch() => _binding = _binding is { } previous
            ? new(previous.Identity, previous.Descriptor) : null;

        public async Task<CandidateLaunchHost?> CaptureHostAsync(string backend, CancellationToken cancellationToken)
        {
            int read = ++_hostReads;
            OnHost?.Invoke(read);
            if (OnHostAsync is { } callback) await callback(read);
            return Host;
        }

        public async Task<CandidateLaunchHost?> CaptureHostForLaunchAsync(TextLaunchBinding expected,
            CancellationToken cancellationToken)
        {
            if (!ReferenceEquals(expected, _binding)) return null;
            var host = await CaptureHostAsync(expected.Descriptor!.Backend, cancellationToken);
            return ReferenceEquals(expected, _binding) ? host : null;
        }

        public bool IsLiveExactModel(string modelPath, string expectedSha256) => true;

        public Task<TextLaunchDescriptorResult> PlanAsync(string modelPath, CancellationToken cancellationToken)
        {
            OnPlan?.Invoke();
            return Task.FromResult(PlannedConfiguration is null
                ? new TextLaunchDescriptorResult(null, "unknown_argument")
                : new TextLaunchDescriptorResult(Descriptor(PlannedConfiguration, modelPath), null));
        }
    }
    // Evidence must be measured under an actual (ld1) launch descriptor to be proof-eligible.
    internal const string ActualLaunchConfiguration = "ld1-sha256:" + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal static CandidateEvaluationEnvironment Environment(string hardware = "gpu-1") => new()
    {
        HardwareFingerprint = hardware, RuntimeFingerprint = "text-cuda:runtime-v1",
        BinaryFingerprint = "binary-sha", ConfigurationFingerprint = ActualLaunchConfiguration,
        WorkloadFingerprint = CandidateTextQualitySuite.WorkloadFingerprint
    };

    internal static CandidateEvaluationEnvironment PerformanceEnvironment(string hardware = "gpu-1") => new()
    {
        HardwareFingerprint = hardware, RuntimeFingerprint = "text-cuda:runtime-v1",
        BinaryFingerprint = "binary-sha", ConfigurationFingerprint = ActualLaunchConfiguration,
        WorkloadFingerprint = CandidateTextPerformanceWorkload.WorkloadFingerprint
    };

    private void WriteProvenance(string? revision = null, string? path = null, bool legacy = false,
        bool missingLicenseEvidence = false)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("payload-1"))).ToLowerInvariant();
        string sourcePath = path ?? _candidate.RepoFilePath;
        var provenance = new ModelDownloadProvenance
        {
            RepoId = _candidate.RepoId, Revision = revision ?? Revision,
            ModelCardUrl = "https://huggingface.co/org/model/tree/" + (revision ?? Revision),
            RepoFilePath = legacy ? null : sourcePath,
            PinnedSourceUrl = legacy ? null : ModelDiscoveryIdentity.PinnedUrl("org/model", revision ?? Revision, sourcePath),
            LicenseMetadataStatus = missingLicenseEvidence
                ? ModelLicenseMetadataStatus.NotProvided : ModelLicenseMetadataStatus.Declared,
            PublisherDeclaredLicense = missingLicenseEvidence ? null : "MIT",
            MetadataObservedUtc = missingLicenseEvidence ? null : Now.AddSeconds(-1),
            ComputedSha256 = hash, IntegrityStatus = "unavailable",
            SizeBytes = 9, FileLastWriteUtc = Now, CompletedUtc = Now
        };
        ModelDownloadProvenanceManifestStore.Upsert(_models, "model.gguf", provenance);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
