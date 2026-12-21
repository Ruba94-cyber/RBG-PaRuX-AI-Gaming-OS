using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateTextPerformanceRunnerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Revision = new('a', 40);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-performance-runner", Guid.NewGuid().ToString("N"));
    private readonly string _models;
    private readonly ModelDiscoveryCandidate _candidate;
    private readonly ModelDiscoveryCatalogStore _catalog;
    private readonly CandidateEvidenceService _service;
    private readonly CandidateEvidenceStore _ledger;
    private Action? _onEvidenceCommit;

    public CandidateTextPerformanceRunnerTests()
    {
        _models = Path.Combine(_root, "models");
        string state = Path.Combine(_root, "state");
        Directory.CreateDirectory(_models);
        _candidate = new ModelDiscoveryCandidate
        {
            Provider = ModelDiscoveryIdentity.Provider, ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion,
            RepoId = "org/model", Revision = Revision, RepoFilePath = "weights/model.gguf",
            Key = ModelDiscoveryIdentity.Key("org/model", Revision, "weights/model.gguf"),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl("org/model", Revision, "weights/model.gguf"),
            DeclaredLicense = "MIT",
            FirstSeenUtc = Now, LastSeenUtc = Now
        };
        _catalog = new ModelDiscoveryCatalogStore(state);
        _catalog.Save(new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { _candidate } });
        _ledger = new CandidateEvidenceStore(state);
        _service = new CandidateEvidenceService(_catalog, _ledger, _models, () =>
        {
            _onEvidenceCommit?.Invoke();
            return Now;
        });
        File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-1");
        ModelDownloadProvenanceManifestStore.Upsert(_models, "model.gguf", new ModelDownloadProvenance
        {
            RepoId = _candidate.RepoId, Revision = Revision,
            ModelCardUrl = "https://huggingface.co/org/model/tree/" + Revision,
            RepoFilePath = _candidate.RepoFilePath, PinnedSourceUrl = _candidate.PinnedUrl,
            LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared,
            PublisherDeclaredLicense = "MIT", MetadataObservedUtc = Now.AddSeconds(-1),
            ComputedSha256 = Hash("payload-1"), IntegrityStatus = "unavailable", SizeBytes = 9,
            FileLastWriteUtc = Now, CompletedUtc = Now
        });
    }

    [Theory]
    [InlineData("pre", true, 0)]
    [InlineData("after-sample", true, 1)]
    [InlineData("after-sample", null, 1)]
    [InlineData("before-next-sample", true, 1)]
    [InlineData("final-ledger-fence", true, 3)]
    [InlineData("final-ledger-fence", null, 3)]
    public async Task Reviewed_Standard_power_loss_does_not_replace_the_durable_performance_ledger(
        string transition, bool? changedPower, int expectedCalls)
    {
        var pin = EnablePublisherPin();
        var legacy = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        Assert.True((await Runner(legacy).RunAsync(_candidate.Key, "model.gguf", default)).Committed);
        string directory = Path.Combine(_root, "state");
        string path = Path.Combine(directory, CandidateEvidenceStore.FileName);
        byte[] before = File.ReadAllBytes(path);
        int lostObservations = 0, afterFirst = 0;
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()));

        bool? Power()
        {
            bool lost = transition switch
            {
                "pre" => true,
                "after-sample" => runtime.Calls == 1,
                "before-next-sample" => runtime.Calls == 1 && ++afterFirst == 2,
                // The scoped temporary exists only during the actual final
                // store observation, not the pre-hash or runner checks.
                "final-ledger-fence" => Directory.GetFiles(directory, CandidateEvidenceStore.FileName + ".*.tmp").Length > 0,
                _ => false
            };
            // Restore AC on the next query, proving one observed loss latches.
            return lost && ++lostObservations == 1 ? changedPower : false;
        }

        CandidateTextPerformanceRunResult result = await Runner(runtime, power: Power).RunReviewedProfileAsync(
            _candidate.Key, "model.gguf", CandidateEvaluationScope.GeneralChatQualityProfileId, pin, default);
        Assert.Equal("Cancelled", result.Status);
        Assert.Equal(changedPower == true ? CandidateEvaluationJobService.OnBattery : CandidateEvaluationJobService.PowerUnknown,
            result.PowerRefusal);
        Assert.False(result.Committed);
        Assert.Null(result.Evidence);
        Assert.Equal(expectedCalls, runtime.Calls);
        Assert.Equal(expectedCalls != 0, runtime.Disposed);
        Assert.Equal(1, lostObservations);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Single(_ledger.Load().Performance);
        Assert.Empty(Directory.GetFiles(directory, CandidateEvidenceStore.FileName + ".*.tmp"));
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("advanced")]
    [InlineData("legacy")]
    [InlineData("cold")]
    public async Task Confirmed_Standard_keeps_all_three_samples_and_other_lanes_do_not_use_the_new_fence(string scope)
    {
        var pin = EnablePublisherPin();
        if (scope == "advanced")
        {
            var catalog = _catalog.Load();
            catalog.Candidates.Single().DeclaredTags = ["uncensored"];
            _catalog.Save(catalog);
        }
        int observations = 0;
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        var runner = Runner(runtime, power: () => { observations++; return false; });
        if (scope == "cold")
        {
            var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
            var cold = await runner.RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key, "model.gguf", pin, store, default);
            Assert.True(cold.Committed);
            Assert.Empty(_ledger.Load().Performance);
        }
        else
        {
            var result = scope == "legacy"
                ? await runner.RunAsync(_candidate.Key, "model.gguf", default)
                : await runner.RunReviewedProfileAsync(_candidate.Key, "model.gguf",
                    CandidateEvaluationScope.GeneralChatQualityProfileId, pin, default);
            Assert.True(result.Committed);
            Assert.Equal(3, Assert.Single(_ledger.Load().Performance).Samples.Count);
        }
        Assert.Equal(3, runtime.Calls);
        if (scope == "standard") Assert.True(observations >= 7);
        else Assert.Equal(0, observations);
    }

    [Fact]
    public async Task An_advanced_run_reclassified_as_Standard_cannot_enter_the_positive_ledger_by_drift()
    {
        var pin = EnablePublisherPin();
        var advanced = _catalog.Load();
        advanced.Candidates.Single().DeclaredTags = ["uncensored"];
        _catalog.Save(advanced);
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()))
        {
            OnResolve = count =>
            {
                if (count != 2) return;
                var catalog = _catalog.Load();
                catalog.Candidates.Single().DeclaredTags = [];
                _catalog.Save(catalog);
            }
        };
        var result = await Runner(runtime).RunReviewedProfileAsync(_candidate.Key, "model.gguf",
            CandidateEvaluationScope.GeneralChatQualityProfileId, pin, default);
        Assert.Equal("Unavailable", result.Status);
        Assert.False(result.Committed);
        Assert.Equal(3, runtime.Calls);
        Assert.Empty(_ledger.Load().Performance);
    }

    [Fact]
    public async Task ThreeSerialSamplesCommitMeasuredAggregatesWithoutResponseText()
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Completed", run.Status);
        Assert.True(run.Committed);
        Assert.Equal(3, runtime.Calls);
        Assert.True(runtime.Disposed);
        Assert.Equal(Path.GetFullPath(Path.Combine(_models, "model.gguf")), runtime.ModelPath);
        Assert.Equal(90, run.Evidence!.TokenCount);
        Assert.Equal(3, run.Evidence.Repetitions);
        Assert.Equal(new[] { 1, 2, 3 }, run.Evidence.Samples.Select(s => s.Repetition));
        Assert.Equal(200, run.Evidence.Metrics.Single(m => m.Name == "prompt_tok_per_s").Value);
        Assert.Equal(100, run.Evidence.Metrics.Single(m => m.Name == "decode_tok_per_s").Value);
        Assert.Equal(450, run.Evidence.Metrics.Single(m => m.Name == "completion_ms").Value);
        Assert.Equal(90, run.Evidence.Metrics.Single(m => m.Name == "ttft_ms").Value);
        string ledger = File.ReadAllText(Path.Combine(_root, "state", CandidateEvidenceStore.FileName));
        Assert.DoesNotContain(CandidateTextPerformanceWorkload.Prompt, ledger);
        Assert.DoesNotContain("payload-1", ledger);
    }

    [Fact]
    public async Task Exact_repeats_keep_zero_positive_and_unknown_prompt_observations_distinct_in_the_ledger()
    {
        var runtime = new FakeRuntime((call, _) => Task.FromResult(call switch
        {
            1 => Valid() with { WholePromptTokens = 20, CachedPromptTokens = 0 },
            2 => Valid() with { WholePromptTokens = 29, CachedPromptTokens = 9 },
            _ => Valid() // Original/legacy shape: absence must reload as unknown, never as zero.
        }));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);

        Assert.Equal("Completed", run.Status);
        Assert.True(run.Committed);
        var samples = Assert.Single(_ledger.Load().Performance).Samples;
        Assert.Equal(new int?[] { 20, 29, null }, samples.Select(s => s.WholePromptTokens));
        Assert.Equal(new int?[] { 0, 9, null }, samples.Select(s => s.CachedPromptTokens));
        Assert.All(samples, sample => Assert.Equal(20, sample.PromptTokens));
        Assert.Equal(200, run.Evidence!.Metrics.Single(m => m.Name == "prompt_tok_per_s").Value);
        string ledger = File.ReadAllText(Path.Combine(_root, "state", CandidateEvidenceStore.FileName));
        Assert.DoesNotContain("\"cachedPromptTokens\": null", ledger);
        Assert.DoesNotContain("\"wholePromptTokens\": null", ledger);
    }

    [Theory]
    [InlineData(0, "ColdObserved")]
    [InlineData(9, "ReuseObserved")]
    [InlineData(null, "Unknown")]
    public async Task Explicit_cold_recipe_keeps_observations_out_of_the_ordinary_ledger(int? observed, string outcome)
    {
        var ordinary = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        Assert.True((await Runner(ordinary).RunAsync(_candidate.Key, "model.gguf", CancellationToken.None)).Committed);
        string path = Path.Combine(_root, "state", CandidateEvidenceStore.FileName);
        byte[] previous = File.ReadAllBytes(path);
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid() with
        {
            WholePromptTokens = 20 + observed, CachedPromptTokens = observed
        }));
        Guid attempt = Guid.NewGuid();
        var run = await Runner(runtime).RunColdDiagnosticAsync(attempt, _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None);

        Assert.Equal("Completed", run.Status);
        Assert.True(run.Committed);
        Assert.Equal(1, runtime.ColdStarts);
        Assert.Equal(0, runtime.OrdinaryStarts);
        Assert.Equal(3, runtime.ColdCalls);
        Assert.Equal(3, runtime.Calls);
        Assert.True(runtime.Disposed);
        var receipt = Assert.Single(store.Read());
        Assert.Equal(attempt, receipt.AttemptId);
        Assert.Equal(outcome, receipt.CacheOutcome);
        Assert.NotEqual(CandidateTextPerformanceWorkload.Sha256, receipt.RecipeSha256);
        Assert.Equal(previous, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Cold_store_never_overwrites_an_attempt_or_moves_a_staged_receipt_after_fence_refusal()
    {
        var pin = EnablePublisherPin();
        string directory = Path.Combine(_root, "state");
        var store = new CandidateColdReceiptStore(directory);
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        var run = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None);
        Assert.True(run.Committed);
        CandidateColdReceipt original = Assert.Single(store.Read());
        Assert.False(store.TryAdd(original, () => throw new InvalidOperationException("duplicate passed fence"), new()));
        byte[] before = File.ReadAllBytes(Path.Combine(directory, CandidateColdReceiptStore.FileName));
        int fences = 0;
        Assert.False(store.TryAdd(original with { AttemptId = Guid.NewGuid() }, () => { fences++; return false; }, new()));
        Assert.Equal(1, fences);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(directory, CandidateColdReceiptStore.FileName)));
        Assert.Empty(Directory.GetFiles(directory, CandidateColdReceiptStore.FileName + ".*.tmp"));
    }

    [Fact]
    public async Task Cold_store_bounds_retention_with_explicit_loss_and_preserves_malformed_existing_bytes()
    {
        var pin = EnablePublisherPin();
        string directory = Path.Combine(_root, "state");
        var store = new CandidateColdReceiptStore(directory);
        var run = await Runner(new FakeRuntime((_, _) => Task.FromResult(Valid()))).RunColdDiagnosticAsync(
            Guid.NewGuid(), _candidate.Key, "model.gguf", pin, store, CancellationToken.None);
        CandidateColdReceipt original = Assert.Single(store.Read());
        for (int i = 0; i < CandidateColdReceiptStore.MaximumReceipts; i++)
            Assert.True(store.TryAdd(original with { AttemptId = Guid.NewGuid() }, () => true, new()));
        var rows = store.Read();
        Assert.Equal(CandidateColdReceiptStore.MaximumReceipts, rows.Count);
        Assert.DoesNotContain(rows, r => r.AttemptId == original.AttemptId);

        string path = Path.Combine(directory, CandidateColdReceiptStore.FileName);
        using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path)))
            Assert.Equal(1, json.RootElement.GetProperty("prunedReceipts").GetInt64());
        const string malformed = """{"schemaVersion":1,"schemaVersion":1,"prunedReceipts":0,"receipts":[]}""";
        File.WriteAllText(path, malformed);
        Assert.Throws<InvalidDataException>(() => store.TryAdd(original, () => true, new()));
        Assert.Equal(malformed, File.ReadAllText(path));
        Assert.True(run.Committed);
    }

    [Fact]
    public async Task Cold_store_cannot_publish_through_a_nonregular_ledger_path()
    {
        var pin = EnablePublisherPin();
        string directory = Path.Combine(_root, "state");
        var store = new CandidateColdReceiptStore(directory);
        var run = await Runner(new FakeRuntime((_, _) => Task.FromResult(Valid()))).RunColdDiagnosticAsync(
            Guid.NewGuid(), _candidate.Key, "model.gguf", pin, store, CancellationToken.None);
        var first = Assert.Single(store.Read());
        string ledger = Path.Combine(directory, CandidateColdReceiptStore.FileName);
        File.Delete(ledger);
        Directory.CreateDirectory(ledger);
        Assert.Throws<InvalidDataException>(() => store.TryAdd(first, () => true, new()));
        Assert.True(Directory.Exists(ledger));
    }

    [Fact]
    public async Task Cold_diagnostic_refuses_same_length_replacement_before_launch()
    {
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("Must not measure"))
        {
            OnResolve = count =>
            {
                if (count == 1) File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-2");
            }
        };
        var run = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None);
        Assert.False(runtime.Started);
        Assert.False(run.Committed);
        Assert.Empty(store.Read());
        Assert.Empty(_ledger.Load().Performance);
    }

    [Fact]
    public async Task Cold_diagnostic_refuses_removed_publisher_pin_at_publication()
    {
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var runtime = new FakeRuntime((call, _) =>
        {
            if (call == 3)
            {
                var catalog = _catalog.Load();
                catalog.Candidates.Single().DeclaredSha256 = null;
                _catalog.Save(catalog);
            }
            return Task.FromResult(Valid() with { WholePromptTokens = 20, CachedPromptTokens = 0 });
        });
        var run = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None);
        Assert.Equal(3, runtime.Calls);
        Assert.False(run.Committed);
        Assert.Null(run.Receipt);
        Assert.Empty(store.Read());
        Assert.Empty(_ledger.Load().Performance);
    }

    [Fact]
    public async Task Cold_diagnostic_does_not_certify_completed_work_when_stop_is_observed()
    {
        using var stop = new CancellationTokenSource();
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var runtime = new FakeRuntime((call, _) =>
        {
            if (call == 3) stop.Cancel();
            return Task.FromResult(Valid() with { WholePromptTokens = 20, CachedPromptTokens = 0 });
        });
        var run = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, stop.Token);
        Assert.Equal("Cancelled", run.Status);
        Assert.Equal("NotCompleted", Assert.Single(store.Read()).CacheOutcome);
        Assert.Empty(_ledger.Load().Performance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cold_receipt_move_and_stop_have_one_attempt_order(bool stopBeforePublication)
    {
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid() with
            { WholePromptTokens = 20, CachedPromptTokens = 0 }));
        var seed = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None);
        Assert.True(seed.Committed);

        var gate = new CandidateColdPublicationGate();
        CandidateColdReceipt next = seed.Receipt! with { AttemptId = Guid.NewGuid() };
        Assert.Equal(!stopBeforePublication, store.TryAdd(next, () =>
        {
            if (stopBeforePublication) gate.RequestStop();
            return true;
        }, gate));
        if (!stopBeforePublication) gate.RequestStop();
        Assert.True(gate.StopRequested);
        Assert.Equal(!stopBeforePublication, store.Read().Any(row => row.AttemptId == next.AttemptId));
        if (!stopBeforePublication)
            Assert.Equal("ColdObserved", store.Read().Single(row => row.AttemptId == next.AttemptId).CacheOutcome);
        Assert.False(store.TryAdd(next with { AttemptId = Guid.NewGuid() }, () => true, gate));
    }

    [Fact]
    public async Task Concurrent_stop_does_not_erase_the_move_already_inside_its_attempt_gate()
    {
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var seed = await Runner(new FakeRuntime((_, _) => Task.FromResult(Valid() with
            { WholePromptTokens = 20, CachedPromptTokens = 0 }))).RunColdDiagnosticAsync(
            Guid.NewGuid(), _candidate.Key, "model.gguf", pin, store, CancellationToken.None);
        Assert.True(seed.Committed);

        var gate = new CandidateColdPublicationGate();
        CandidateColdReceipt next = seed.Receipt! with { AttemptId = Guid.NewGuid() };
        using var allowMove = new ManualResetEventSlim();
        var enteredFence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteringStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        Task<bool> append = Task.Run(() => store.TryAdd(next, () =>
        {
            enteredFence.SetResult();
            return allowMove.Wait(timeout);
        }, gate));
        Task? stop = null;
        try
        {
            await enteredFence.Task.WaitAsync(timeout);
            stop = Task.Run(() =>
            {
                enteringStop.SetResult();
                gate.RequestStop();
            });
            await enteringStop.Task.WaitAsync(timeout);
        }
        finally { allowMove.Set(); }
        Assert.True(await append.WaitAsync(timeout));
        await stop!.WaitAsync(timeout);
        Assert.True(gate.StopRequested);
        Assert.Equal("ColdObserved", store.Read().Single(row => row.AttemptId == next.AttemptId).CacheOutcome);
    }

    [Fact]
    public async Task Cold_runner_records_cancellation_when_attempt_stop_precedes_durable_receipt()
    {
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var gate = new CandidateColdPublicationGate();
        var runtime = new FakeRuntime((call, _) =>
        {
            if (call == 3) gate.RequestStop();
            return Task.FromResult(Valid() with { WholePromptTokens = 20, CachedPromptTokens = 0 });
        });
        var result = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None, gate);
        Assert.Equal("Cancelled", result.Status);
        Assert.Equal("NotCompleted", Assert.Single(store.Read()).CacheOutcome);
        Assert.Empty(_ledger.Load().Performance);
    }

    [Fact]
    public async Task Cold_start_without_an_attested_runtime_port_cannot_call_the_ordinary_starter_or_measure()
    {
        var pin = EnablePublisherPin();
        var store = new CandidateColdReceiptStore(Path.Combine(_root, "state"));
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("No measurement"))
            { SupportsColdStart = false };
        var result = await Runner(runtime).RunColdDiagnosticAsync(Guid.NewGuid(), _candidate.Key,
            "model.gguf", pin, store, CancellationToken.None);
        Assert.Equal("Failed", result.Status);
        Assert.Equal(1, runtime.ColdStarts);
        Assert.Equal(0, runtime.OrdinaryStarts);
        Assert.Equal(0, runtime.Calls);
        Assert.Equal("cold_child_peer_unverified", Assert.Single(store.Read()).FailureReason);
        Assert.Empty(_ledger.Load().Performance);
    }

    [Fact]
    public void Cold_recipe_wire_explicitly_sets_both_cache_controls_without_other_mutation()
    {
        var payload = new System.Text.Json.Nodes.JsonObject { ["stream"] = true };
        CandidateColdPerformanceRecipe.V1.Apply(payload);
        Assert.True(payload["stream"]!.GetValue<bool>());
        Assert.False(payload["cache_prompt"]!.GetValue<bool>());
        Assert.Equal(0, payload["n_cache_reuse"]!.GetValue<int>());
        Assert.Equal(3, payload.Count);
    }

    private CandidateEvaluationReviewedPublisherPin EnablePublisherPin()
    {
        var catalog = _catalog.Load();
        catalog.Candidates.Single().DeclaredSizeBytes = 9;
        catalog.Candidates.Single().DeclaredSha256 = Hash("payload-1");
        _catalog.Save(catalog);
        var provenance = ModelDownloadProvenanceManifestStore.Get(_models, "model.gguf")!;
        provenance.ExpectedSha256 = Hash("payload-1");
        provenance.IntegrityStatus = "verified";
        ModelDownloadProvenanceManifestStore.Upsert(_models, "model.gguf", provenance);
        return new(Revision, Hash("payload-1"), 9);
    }

    [Theory]
    [InlineData(CandidateEvaluationScope.ReasoningDiagnosticProfileId)]
    [InlineData(CandidateEvaluationScope.CodingDiagnosticProfileId)]
    [InlineData(CandidateEvaluationScope.ToolUseDiagnosticProfileId)]
    public async Task Quality_only_diagnostic_cannot_start_a_performance_run(string profileId)
    {
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("No performance call"));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunProfileAsync(_candidate.Key,
            "model.gguf", profileId, CancellationToken.None);
        Assert.Equal("Unavailable", run.Status);
        Assert.False(runtime.Started);
        Assert.Empty(_ledger.Load().Performance);
    }

    [Fact]
    public async Task LicenseDriftDuringRuntimeResolutionPreventsPerformanceRuntimeStart()
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()))
        {
            OnResolve = count =>
            {
                if (count != 1) return;
                ModelDiscoveryCatalog catalog = _catalog.Load();
                catalog.Candidates.Single().DeclaredLicense = "Apache-2.0";
                _catalog.Save(catalog);
            }
        };

        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);

        Assert.Equal("Unavailable", run.Status);
        Assert.False(run.Committed);
        Assert.False(runtime.Started);
        Assert.Empty(run.Evidence!.Samples);
    }

    [Fact]
    public void SseParserMeasuresFirstVisibleContentAndStreamCompletionSeparately()
    {
        var parser = new CandidatePerformanceStreamParser("alias");
        parser.AcceptLine("data: {\"model\":\"alias\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"}}]}", 5);
        parser.AcceptLine("", 5);
        parser.AcceptLine("data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"plan\"}}]}", 10);
        parser.AcceptLine("", 10);
        parser.AcceptLine("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"}}]}", 20);
        parser.AcceptLine("", 20);
        parser.AcceptLine("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\" tail\"},\"finish_reason\":\"stop\"}],\"timings\":{\"prompt_n\":20,\"prompt_ms\":100,\"predicted_n\":30,\"predicted_ms\":300}}", 40);
        parser.AcceptLine("", 40);
        parser.AcceptLine("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":30,\"total_tokens\":50}}", 45);
        parser.AcceptLine("", 45);
        parser.AcceptLine("data: [DONE]", 50);
        parser.AcceptLine("", 50);
        TextPerformanceCompletion measured = parser.Complete(60);
        Assert.Equal(20, measured.TimeToFirstTokenMilliseconds);
        Assert.Equal(60, measured.CompletionMilliseconds);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void SseParserRejectsMissingVisibleContentOrTruncatedEnd(bool includeVisible, bool includeDone)
    {
        var parser = new CandidatePerformanceStreamParser("alias");
        string delta = includeVisible ? "\"content\":\"answer\"" : "\"reasoning_content\":\"plan\"";
        parser.AcceptLine("data: {\"model\":\"alias\",\"choices\":[{\"index\":0,\"delta\":{" + delta + "}}]}", 10);
        parser.AcceptLine("", 10);
        parser.AcceptLine("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"timings\":{\"prompt_n\":20,\"prompt_ms\":100,\"predicted_n\":30,\"predicted_ms\":300}}", 20);
        parser.AcceptLine("", 20);
        if (includeDone) { parser.AcceptLine("data: [DONE]", 30); parser.AcceptLine("", 30); }
        Assert.Throws<InvalidDataException>(() => parser.Complete(50));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Captured_compatible_done_is_accepted_only_after_a_real_line_delimiter(bool terminated)
    {
        string captured = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "performance-stream",
            "qwen3-4b-q4km-b10549-stop.sse")).TrimEnd('\r', '\n');
        using var source = new StringReader(captured + (terminated ? "\n" : string.Empty));
        var lines = new PaRuX.Intelligence.BoundedSseLineReader(source);
        var parser = new CandidatePerformanceStreamParser(CapturedAlias);
        async Task<TextPerformanceCompletion> Read()
        {
            double elapsed = 0;
            while (await lines.ReadFramedLineAsync(CancellationToken.None) is { } line)
                parser.AcceptLine(line.Text, ++elapsed, line.IsTerminated);
            return parser.Complete(elapsed + 1);
        }

        if (terminated) Assert.Equal(49, (await Read()).GeneratedTokens);
        else Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(await Assert.ThrowsAsync<InvalidDataException>(Read)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_production_measurement_reader_does_not_repair_invalid_utf8(bool valid)
    {
        byte[] captured = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "performance-stream",
            "qwen3-4b-q4km-b10549-stop.sse"));
        byte[] comment = valid ? Encoding.UTF8.GetBytes(": café\n") : [(byte)':', (byte)' ', 0xc3, (byte)'\n'];
        using var stream = new MemoryStream([.. comment, .. captured]);
        Task<TextPerformanceCompletion> Read() => LlamaTextQualitySession.ReadPerformanceResponseAsync(
            stream, CapturedAlias, System.Diagnostics.Stopwatch.StartNew(), CancellationToken.None);
        if (valid) Assert.Equal(49, (await Read()).GeneratedTokens);
        else Assert.Equal("stream_malformed",
            PerformanceStreamException.CodeOf(await Assert.ThrowsAsync<InvalidDataException>(Read)));
    }

    [Fact]
    public void Ambiguous_duplicate_timing_fields_do_not_certify_the_sample()
    {
        var parser = new CandidatePerformanceStreamParser("alias");
        parser.AcceptLine("""data: {"timings":{"prompt_n":20,"prompt_n":21,"prompt_ms":20,"predicted_n":10,"predicted_ms":2}}""", 1);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => parser.AcceptLine("", 1));
    }

    [Fact]
    public void A_stop_sample_over_the_requested_bound_is_refused()
    {
        var parser = new CandidatePerformanceStreamParser("alias", 16);
        parser.AcceptLine("""data: {"model":"alias","choices":[{"index":0,"delta":{"content":"visible"},"finish_reason":"stop"}],"timings":{"prompt_n":20,"prompt_ms":30,"predicted_n":17,"predicted_ms":200}}""", 12);
        parser.AcceptLine("", 12);
        parser.AcceptLine("data: [DONE]", 25);
        Assert.Equal("stream_invalid", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => parser.Complete(50))));
    }

    [Fact]
    public void SseParserRejectsMalformedJsonAndMissingFinishReason()
    {
        var malformed = new CandidatePerformanceStreamParser("alias");
        malformed.AcceptLine("data: {bad", 1);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => malformed.AcceptLine("", 1));

        var unfinished = new CandidatePerformanceStreamParser("alias");
        unfinished.AcceptLine("data: {\"model\":\"alias\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"}}],\"timings\":{\"prompt_n\":20,\"prompt_ms\":100,\"predicted_n\":30,\"predicted_ms\":300}}", 10);
        unfinished.AcceptLine("", 10);
        unfinished.AcceptLine("data: [DONE]", 20);
        unfinished.AcceptLine("", 20);
        Assert.Throws<InvalidDataException>(() => unfinished.Complete(30));
    }

    [Fact]
    public void SseParserRejectsDataAfterDoneAndInvalidTerminalUsageFrames()
    {
        var afterDone = new CandidatePerformanceStreamParser("alias");
        afterDone.AcceptLine("data: [DONE]", 1);
        afterDone.AcceptLine("", 1);
        Assert.Throws<InvalidDataException>(() => afterDone.AcceptLine("data: {}", 2));

        var prematureUsage = new CandidatePerformanceStreamParser("alias");
        prematureUsage.AcceptLine("data: {\"choices\":[],\"usage\":{}}", 1);
        Assert.Throws<InvalidDataException>(() => prematureUsage.AcceptLine("", 1));
    }

    [Fact]
    public async Task BoundedReadStreamRejectsAnOversizedSingleLineAtTheByteLimit()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(new string('x', 1024));
        using var source = new MemoryStream(bytes);
        using var bounded = new BoundedReadStream(source, 16);
        using var reader = new StreamReader(bounded, Encoding.UTF8, false, 128, leaveOpen: true);

        await Assert.ThrowsAsync<InvalidDataException>(async () => { await reader.ReadLineAsync(); });
        Assert.Equal(17, source.Position);
    }

    [Fact]
    public async Task BoundedReadStreamAcceptsExactLimitAtEndOfStream()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(new string('x', 16));
        using var source = new MemoryStream(bytes);
        using var bounded = new BoundedReadStream(source, 16);
        using var reader = new StreamReader(bounded, Encoding.UTF8, false, 128, leaveOpen: true);

        Assert.Equal(new string('x', 16), await reader.ReadLineAsync());
        Assert.Null(await reader.ReadLineAsync());
    }

    [Theory]
    [InlineData(0, 100, 30, 300, 450)]
    [InlineData(20, 0, 30, 300, 450)]
    [InlineData(20, 100, 0, 300, 450)]
    [InlineData(20, 100, 30, 0, 450)]
    [InlineData(20, 100, 30, 300, 0)]
    [InlineData(20, 100, 30, 300, double.NaN)]
    public async Task InvalidMeasurementsNeverComplete(int prompt, double promptMs, int generated,
        double decodeMs, double completionMs)
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(new TextPerformanceCompletion(
            prompt, promptMs, generated, decodeMs, completionMs, 10)));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", run.Status);
        Assert.True(runtime.Disposed);
        Assert.False(run.Evidence!.Completed);
    }

    [Fact]
    public async Task MissingRuntimeAndGamingAreUnavailableWithoutChild()
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid())) { Available = false };
        Assert.Equal("Unavailable", (await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None)).Status);
        Assert.Equal("Unavailable", (await Runner(runtime, () => true).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None)).Status);
        Assert.False(runtime.Started);
    }

    [Fact]
    public async Task PreCancelledRequestDoesNotStartOrCommit()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", cts.Token);
        Assert.Equal("Cancelled", run.Status);
        Assert.False(run.Committed);
        Assert.False(runtime.Started);
    }

    [Theory]
    [InlineData("hardware")]
    [InlineData("runtime")]
    [InlineData("binary")]
    [InlineData("configuration")]
    [InlineData("workload")]
    public async Task EnvironmentDriftAfterSamplesFails(string field)
    {
        string? runtimeDrift = null;
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()))
        { OnResolve = count => { if (count == 2) runtimeDrift = field; } };
        runtime.Drift = () => runtimeDrift;
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", run.Status);
        Assert.False(run.Evidence!.Completed);
        Assert.True(runtime.Disposed);
    }

    [Fact]
    public async Task RequestTimeoutFailsAndDisposesChild()
    {
        var runtime = new FakeRuntime((_, _) => throw new OperationCanceledException());
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", run.Status);
        Assert.True(runtime.Disposed);
    }

    [Fact]
    public async Task ByteChangeBetweenSnapshotAndLeaseBlocksStart()
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()))
        { OnResolve = count => { if (count == 1) File.WriteAllText(Path.Combine(_models, "model.gguf"), "payload-2"); } };
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.False(run.Committed);
        Assert.False(runtime.Started);
    }

    [Fact]
    public async Task LeaseBlocksModificationDuringChildAndDisposesIt()
    {
        bool blocked = false;
        var runtime = new FakeRuntime((_, _) =>
        {
            try { using var writer = new FileStream(Path.Combine(_models, "model.gguf"),
                FileMode.Open, FileAccess.Write, FileShare.None); }
            catch (IOException) { blocked = true; }
            return Task.FromResult(Valid());
        });
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.True(blocked);
        Assert.True(runtime.Disposed);
        Assert.True(run.Committed);
    }

    [Fact]
    public async Task CancellationAndFailureDisposeChildWithoutPositiveEvidence()
    {
        using var cts = new CancellationTokenSource();
        var cancel = new FakeRuntime((_, ct) => { cts.Cancel(); return Task.FromCanceled<TextPerformanceCompletion>(ct); });
        CandidateTextPerformanceRunResult cancelled = await Runner(cancel).RunAsync(_candidate.Key,
            "model.gguf", cts.Token);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.True(cancel.Disposed);
        var failed = new FakeRuntime((_, _) => throw new IOException("sensitive response"));
        CandidateTextPerformanceRunResult error = await Runner(failed).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", error.Status);
        Assert.True(failed.Disposed);
        Assert.DoesNotContain("sensitive response", File.ReadAllText(
            Path.Combine(_root, "state", CandidateEvidenceStore.FileName)));
    }

    [Fact]
    public async Task LateCancellationOrGamingCannotCommitPositiveEvidence()
    {
        using var cts = new CancellationTokenSource();
        var cancel = new FakeRuntime((_, _) => Task.FromResult(Valid()))
        { OnResolve = count => { if (count == 2) cts.Cancel(); } };
        CandidateTextPerformanceRunResult cancelled = await Runner(cancel).RunAsync(_candidate.Key,
            "model.gguf", cts.Token);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.False(cancelled.Evidence!.Completed);
        bool gaming = false;
        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()))
        { OnResolve = count => { if (count == 2) gaming = true; } };
        CandidateTextPerformanceRunResult stopped = await Runner(runtime, () => gaming).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Cancelled", stopped.Status);
        Assert.False(stopped.Evidence!.Completed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Stop_during_a_positive_write_retains_only_cancelled_measurements(bool cancel, bool retire)
    {
        using var cts = new CancellationTokenSource();
        int commitAttempts = 0, gaming = 0;
        _onEvidenceCommit = () =>
        {
            if (Interlocked.Increment(ref commitAttempts) != 1) return;
            if (retire)
            {
                _candidate.Disposition = "ignored";
                _candidate.IgnoredUtc = Now;
                _catalog.Save(new ModelDiscoveryCatalog { Candidates = new() { _candidate } });
            }
            if (cancel) cts.Cancel();
            else Volatile.Write(ref gaming, 1);
        };

        var runtime = new FakeRuntime((_, _) => Task.FromResult(Valid()));
        CandidateTextPerformanceRunResult run = await Runner(runtime, () => Volatile.Read(ref gaming) == 1)
            .RunAsync(_candidate.Key, "model.gguf", cts.Token);
        Assert.Equal(!retire, run.Committed);
        Assert.Equal("Cancelled", run.Status);
        Assert.Equal(2, commitAttempts);
        Assert.True(runtime.Disposed);
        Assert.Equal(3, runtime.Calls);
        if (retire)
        {
            Assert.Empty(_ledger.Load().Performance);
            return;
        }

        CandidatePerformanceEvidence stored = Assert.Single(_ledger.Load().Performance);
        Assert.Equal("Cancelled", stored.ExecutionStatus);
        Assert.False(stored.Completed);
        Assert.True(stored.Cancelled);
        Assert.Equal(3, stored.Repetitions);
        Assert.Equal(90, stored.TokenCount);
    }

    private const string CapturedAlias = "parux-performance-test";

    private static TextPerformanceCompletion ParseCapture(string fileName, Func<string, string>? mutate = null)
    {
        string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "performance-stream", fileName));
        if (mutate is not null) text = mutate(text);
        var parser = new CandidatePerformanceStreamParser(CapturedAlias);
        double t = 0;
        foreach (string line in text.Split('\n')) parser.AcceptLine(line.TrimEnd('\r'), t += 1);
        return parser.Complete(t + 1);
    }

    [Fact]
    public void RealQwen35CaptureEndingAtTheTokenBoundParsesAsTruthfulLength()
    {
        // Raw SSE from llama.cpp b10549 text-cuda, Qwen3.5-4B Q4_K_M: the paragraph exceeds max_tokens=96.
        TextPerformanceCompletion measured = ParseCapture("qwen3.5-4b-q4km-b10549-length.sse");
        Assert.Equal("length", measured.FinishReason);
        Assert.Equal(96, measured.GeneratedTokens);
        Assert.Equal(43, measured.PromptTokens);
    }

    [Fact]
    public void RealQwen3CaptureStillParsesAsStop()
    {
        TextPerformanceCompletion measured = ParseCapture("qwen3-4b-q4km-b10549-stop.sse");
        Assert.Equal("stop", measured.FinishReason);
        Assert.Equal(49, measured.GeneratedTokens);
    }

    [Fact]
    public void LengthEndBelowTheExactTokenBoundFailsClosed()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => ParseCapture(
            "qwen3.5-4b-q4km-b10549-length.sse",
            text => text.Replace("\"predicted_n\":96", "\"predicted_n\":95")
                .Replace("\"completion_tokens\":96", "\"completion_tokens\":95")));
        Assert.Equal("length_not_at_bound", PerformanceStreamException.CodeOf(ex));
    }

    [Theory]
    [InlineData("\"predicted_n\":96", "\"predicted_n\":95")]
    [InlineData("\"completion_tokens\":96", "\"completion_tokens\":95")]
    public void LengthWithUsageAndTimingsDisagreeingFailsClosed(string from, string to)
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => ParseCapture(
            "qwen3.5-4b-q4km-b10549-length.sse", text => text.Replace(from, to)));
        Assert.Equal("usage_timings_disagree", PerformanceStreamException.CodeOf(ex));
    }

    [Fact]
    public void UnknownFinishReasonFailsClosedWithCode()
    {
        var ex = Assert.Throws<InvalidDataException>(() => ParseCapture(
            "qwen3.5-4b-q4km-b10549-length.sse", text => text.Replace("\"finish_reason\":\"length\"", "\"finish_reason\":\"content_filter\"")));
        Assert.Equal("finish_reason_invalid", PerformanceStreamException.CodeOf(ex));
    }

    [Fact]
    public async Task LengthBoundedSamplesCommitWithTruthfulFinishReason()
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(new TextPerformanceCompletion(
            43, 280, CandidateTextPerformanceWorkload.MaxTokens, 560, 900, 100, "length")));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Completed", run.Status);
        Assert.True(run.Committed);
        Assert.All(run.Evidence!.Samples, s => Assert.Equal("length", s.FinishReason));
        Assert.Null(run.Evidence.FailureReason);
        Assert.Contains("\"finishReason\": \"length\"",
            File.ReadAllText(Path.Combine(_root, "state", CandidateEvidenceStore.FileName)));
    }

    [Fact]
    public async Task LengthBelowTheBoundIsNeverAcceptedByTheRunner()
    {
        var runtime = new FakeRuntime((_, _) => Task.FromResult(new TextPerformanceCompletion(
            43, 280, 30, 560, 900, 100, "length")));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", run.Status);
        Assert.Equal("measurement_invalid", run.Evidence!.FailureReason);
    }

    [Fact]
    public async Task FailedRunPersistsBoundedReasonCodeWithoutExceptionText()
    {
        var runtime = new FakeRuntime((_, _) => throw PerformanceStreamException.Create(
            "finish_reason_invalid", "secret model text /private/path"));
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", run.Status);
        Assert.True(run.Committed);
        Assert.Equal("finish_reason_invalid", run.Evidence!.FailureReason);
        string ledger = File.ReadAllText(Path.Combine(_root, "state", CandidateEvidenceStore.FileName));
        Assert.Contains("\"failureReason\": \"finish_reason_invalid\"", ledger);
        Assert.DoesNotContain("secret model text", ledger);
        Assert.Equal("finish_reason_invalid",
            _ledger.Load().Performance.Single().FailureReason);
    }

    [Fact]
    public async Task RequestTimeoutRecordsTimeoutCode()
    {
        var runtime = new FakeRuntime((_, _) => throw new OperationCanceledException());
        CandidateTextPerformanceRunResult run = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("request_timeout", run.Evidence!.FailureReason);
    }

    [Fact]
    public void LengthWithoutUsageCompletionTokensFailsClosed()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => ParseCapture(
            "qwen3.5-4b-q4km-b10549-length.sse",
            text => text.Replace(",\"usage\":{\"completion_tokens\":96,", ",\"usage\":{")));
        Assert.Equal("length_not_at_bound", PerformanceStreamException.CodeOf(ex));
    }

    [Fact]
    public void StopWithUsageDisagreeingWithTimingsFailsClosed()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => ParseCapture("qwen3-4b-q4km-b10549-stop.sse",
            text => text.Replace("\"completion_tokens\":49", "\"completion_tokens\":48")));
        Assert.Equal("usage_timings_disagree", PerformanceStreamException.CodeOf(ex));
    }

    private static TextPerformanceCompletion ParseCaptureWithSecondTiming(bool matches)
    {
        const string terminal = """data: {"choices":[],"""; // Fixture timing evidence is on this terminal frame.
        string earlier = """data: {"timings":{"prompt_n":43,"prompt_ms":56.027,"predicted_n":49,"predicted_ms":243.787}}""";
        if (!matches) earlier = earlier.Replace("243.787", "2", StringComparison.Ordinal);
        return ParseCapture("qwen3-4b-q4km-b10549-stop.sse",
            text =>
            {
                int idStart = text.IndexOf("\"id\":", StringComparison.Ordinal);
                int idEnd = text.IndexOf(',', idStart);
                string identity = text[idStart..idEnd];
                return text.Replace(terminal, earlier.Insert("data: {".Length, identity + ",")
                    + "\n\n" + terminal, StringComparison.Ordinal);
            });
    }

    [Fact]
    public void IdenticalRepeatedTimingFramesDoNotChangeTheMeasurement()
    {
        Assert.Equal(243.787, ParseCaptureWithSecondTiming(matches: true).DecodeMilliseconds);
    }

    [Fact]
    public async Task ConflictingTimingFramesLeaveFailedEvidenceWithoutASample()
    {
        var error = Assert.Throws<InvalidDataException>(() => ParseCaptureWithSecondTiming(matches: false));
        Assert.Contains("timings disagree", error.Message);

        var runtime = new FakeRuntime((_, _) => Task.FromResult(ParseCaptureWithSecondTiming(matches: false)));
        CandidateTextPerformanceRunResult result = await Runner(runtime).RunAsync(_candidate.Key,
            "model.gguf", CancellationToken.None);
        Assert.Equal("Failed", result.Status);
        Assert.True(result.Committed);
        var evidence = Assert.Single(_ledger.Load().Performance);
        Assert.Equal("stream_invalid", evidence.FailureReason);
        Assert.Empty(evidence.Samples);
    }

    [Theory]
    [InlineData("""{"choices":[null]}""")]
    [InlineData("""{"choices":[{"index":"0"}]}""")]
    [InlineData("""{"timings":{"prompt_n":"43","prompt_ms":56.027,"predicted_n":49,"predicted_ms":243.787}}""")]
    [InlineData("null")]
    public void MalformedPerformanceShapesProduceBoundedStreamErrors(string eventData)
    {
        var parser = new CandidatePerformanceStreamParser("alias");
        parser.AcceptLine("data: " + eventData, 10);
        var error = Assert.Throws<InvalidDataException>(() => parser.AcceptLine("", 11));
        Assert.Equal("stream_invalid", CandidateTextPerformanceRunner.FailureCode(error));
    }

    [Fact]
    public void RepeatedFinishFrameAndContentAfterFinishFailClosed()
    {
        string finish = "data: {\"choices\":[{\"finish_reason\":\"stop\",\"index\":0,\"delta\":{}}],\"model\":\"" + CapturedAlias + "\"}\n\n";
        string late = "data: {\"choices\":[{\"finish_reason\":null,\"index\":0,\"delta\":{\"content\":\"x\"}}],\"model\":\"" + CapturedAlias + "\"}\n\n";
        InvalidDataException repeated = Assert.Throws<InvalidDataException>(() => ParseCapture("qwen3-4b-q4km-b10549-stop.sse",
            text => InsertBoundFrame(text, finish)));
        Assert.Equal("finish_reason_repeated", PerformanceStreamException.CodeOf(repeated));
        InvalidDataException after = Assert.Throws<InvalidDataException>(() => ParseCapture("qwen3-4b-q4km-b10549-stop.sse",
            text => InsertBoundFrame(text, late)));
        Assert.Equal("content_after_finish", PerformanceStreamException.CodeOf(after));

        static string InsertBoundFrame(string capture, string frame)
        {
            // Keep the original completion identity so the frame reaches the
            // finish-order rule rather than the separate missing-ID rule.
            using var first = System.Text.Json.JsonDocument.Parse(capture["data: ".Length..capture.IndexOf('\n')]);
            string identity = first.RootElement.GetProperty("id").GetRawText();
            const string terminal = "data: {\"choices\":[],";
            return capture.Replace(terminal, frame.Insert("data: {".Length, "\"id\":" + identity + ",")
                + terminal, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("browser", true, false)]
    [InlineData("paired", true, false)]
    [InlineData("desktop", false, false)]
    [InlineData("desktop", true, true)]
    public void Cold_routes_refuse_non_owner_or_tunnel_before_start_or_stop(string owner, bool loopback, bool tunneled)
    {
        var pin = EnablePublisherPin();
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("Must not infer"));
        using var jobs = ColdJobs(runtime);
        var context = ColdContext(owner, loopback, tunneled);
        string id = Guid.NewGuid().ToString("N");
        Assert.Equal(403, Status(CandidateColdDiagnosticWire.Capability(jobs, context)));
        Assert.Equal(403, Status(CandidateColdDiagnosticWire.Start(_candidate.Key, ColdRequest(pin),
            jobs, false, context, ColdJson)));
        Assert.Equal(403, Status(CandidateColdDiagnosticWire.Observe(id, jobs, context, cancel: false)));
        Assert.Equal(403, Status(CandidateColdDiagnosticWire.Observe(id, jobs, context, cancel: true)));
        Assert.False(runtime.Started);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("not-only")]
    [InlineData("false-recipe")]
    [InlineData("null-recipe")]
    [InlineData("legacy-profile")]
    [InlineData("missing-pin")]
    [InlineData("duplicate")]
    [InlineData("alias")]
    [InlineData("stale-pin")]
    public void Cold_start_never_falls_back_to_ordinary_evaluation_when_intent_is_ambiguous_or_stale(string mutation)
    {
        var pin = EnablePublisherPin();
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("Must not infer"));
        using var jobs = ColdJobs(runtime);
        using var doc = JsonDocument.Parse(mutation switch
        {
            "unknown" => ColdRequest(pin).GetRawText().Replace(CandidateColdPerformanceRecipe.Id, "cold-unknown"),
            "false-recipe" => ColdRequest(pin).GetRawText().Replace(JsonSerializer.Serialize(CandidateColdPerformanceRecipe.Id), "false"),
            "null-recipe" => ColdRequest(pin).GetRawText().Replace(JsonSerializer.Serialize(CandidateColdPerformanceRecipe.Id), "null"),
            "not-only" => ColdRequest(pin).GetRawText().Replace("true", "false"),
            "legacy-profile" => ColdRequest(pin).GetRawText().Replace(CandidateEvaluationScope.GeneralChatQualityProfileId,
                CandidateTextQualitySuite.ProfileId),
            "missing-pin" => ColdRequest(pin).GetRawText().Replace("reviewedPublisherSha256", "ignored"),
            "duplicate" => ColdRequest(pin).GetRawText().Insert(1, string.Concat((char)34, "evaluationOnly", (char)34, ":false,")),
            "alias" => ColdRequest(pin).GetRawText().Replace("performanceRecipe", "PerformanceRecipe"),
            _ => ColdRequest(pin with { Sha256 = new string('b', 64) }).GetRawText()
        });
        var result = CandidateColdDiagnosticWire.Start(_candidate.Key, doc.RootElement, jobs, false, ColdContext(), ColdJson);
        Assert.Equal(mutation == "stale-pin" ? 409 : 400, Status(result));
        Assert.False(runtime.Started);
        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task Ordinary_wire_shape_and_malformed_rejection_remain_compatible()
    {
        var pin = EnablePublisherPin();
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("Must not infer"));
        using var jobs = ColdJobs(runtime);
        var context = ColdContext();
        using var malformed = JsonDocument.Parse("""{"managedFileName":5}""");
        using var extra = JsonDocument.Parse("""{"managedFileName":"model.gguf","mystery":1}""");
        Assert.Equal(400, Status(CandidateColdDiagnosticWire.Start(_candidate.Key, malformed.RootElement, jobs, false, context, ColdJson)));
        Assert.Equal(400, Status(CandidateColdDiagnosticWire.Start(_candidate.Key, extra.RootElement, jobs, false, context, ColdJson)));
        var priorCoreBody = ColdRequest(pin).Deserialize<StartCandidateEvaluationJobRequest>(ColdJson);
        Assert.Single(priorCoreBody!.OtherFields!);
        Assert.True(priorCoreBody.OtherFields!.ContainsKey("performanceRecipe"));
        using var ordinary = JsonDocument.Parse("""{"ManagedFileName":"model.gguf"}""");
        var response = CandidateColdDiagnosticWire.Start(_candidate.Key, ordinary.RootElement, jobs, false, context, ColdJson);
        Assert.Equal(202, Status(response));
        var accepted = Assert.IsType<Accepted<CandidateEvaluationJobAccepted>>(response);
        string id = Assert.IsType<CandidateEvaluationJobAccepted>(accepted.Value).JobId;
        Assert.Equal("/api/v1/models/evaluation-jobs/" + id, accepted.Location);
        Assert.NotNull(jobs.Get(id));
        Assert.Equal(404, Status(CandidateColdDiagnosticWire.Observe(id, jobs, context, cancel: false)));
        await jobs.StopAsync(CancellationToken.None);
        Assert.False(runtime.Started);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, null)]
    public void Cold_job_preserves_gaming_and_power_admission(bool gaming, bool? battery)
    {
        var pin = EnablePublisherPin();
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("Must not infer"));
        using var jobs = ColdJobs(runtime, power: () => battery);
        Assert.Equal(409, Status(CandidateColdDiagnosticWire.Start(_candidate.Key, ColdRequest(pin), jobs,
            gaming, ColdContext(), ColdJson)));
        Assert.False(runtime.Started);
    }

    [Fact]
    public async Task Cold_route_uses_one_slot_without_normal_history_or_ranking_and_recovers_exact_receipt_after_restart()
    {
        var pin = EnablePublisherPin();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeRuntime(async (call, ct) =>
        {
            if (call == 1)
            {
                holding.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return Valid() with { WholePromptTokens = 20, CachedPromptTokens = 0 };
        });
        string state = Path.Combine(_root, "state");
        string jobHistory = Path.Combine(state, CandidateEvaluationJobStore.FileName);
        var ordinarySummaryStore = new CandidateEvaluationJobStore(state);
        string ordinaryId = Guid.NewGuid().ToString("N");
        ordinarySummaryStore.Save([new CandidateEvaluationJobStatus
        {
            JobId = ordinaryId, CandidateKey = _candidate.Key, Status = "Completed", Phase = "Done",
            StartedUtc = Now.AddMinutes(-2), CompletedUtc = Now.AddMinutes(-1)
        }]);
        byte[] before = File.ReadAllBytes(jobHistory);
        using var jobs = ColdJobs(runtime);
        var context = ColdContext();
        var capability = Assert.IsAssignableFrom<IValueHttpResult>(CandidateColdDiagnosticWire.Capability(jobs, context));
        Assert.Equal(CandidateColdPerformanceRecipe.Id, JsonSerializer.SerializeToElement(capability.Value, ColdJson)
            .GetProperty("performanceRecipe").GetString());
        string id = Accepted(CandidateColdDiagnosticWire.Start(_candidate.Key, ColdRequest(pin), jobs, false, context, ColdJson));
        try
        {
            await holding.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(409, Status(CandidateColdDiagnosticWire.Start(_candidate.Key, ColdRequest(pin), jobs, false, context, ColdJson)));
            Assert.Equal("Busy", jobs.TryStart(_candidate.Key, "model.gguf", CancellationToken.None).Outcome);
            Assert.Null(jobs.Get(id));
            Assert.Null(jobs.Cancel(id));
            Assert.Equal(ordinaryId, Assert.Single(jobs.List()).JobId);
            Assert.Equal(404, Status(CandidateColdDiagnosticWire.Observe(ordinaryId, jobs, context, cancel: true)));
            Assert.Null(Result(CandidateColdDiagnosticWire.Observe(id, jobs, context, cancel: false)).CacheOutcome);
        }
        finally { release.TrySetResult(); }
        var actual = await TerminalCold(id, jobs);
        Assert.Equal("Completed", actual.Status);
        Assert.Equal("ColdObserved", actual.CacheOutcome);
        Assert.Equal(3, runtime.ColdCalls);
        Assert.Equal(before, File.ReadAllBytes(jobHistory));
        Assert.Empty(_ledger.Load().Performance);
        Assert.Empty(_ledger.Load().Quality);
        using var reopened = ColdJobs(runtime);
        CandidateColdJobStatus historical = Result(CandidateColdDiagnosticWire.Observe(id, reopened, context, cancel: true));
        Assert.Equal("ColdObserved", historical.CacheOutcome);
        Assert.Null(historical.StartedUtc);
        Assert.Equal(404, Status(CandidateColdDiagnosticWire.Observe(Guid.NewGuid().ToString("N"), reopened, context, cancel: false)));
        Assert.Equal(3, runtime.Calls);
        Assert.Equal(before, File.ReadAllBytes(jobHistory));
    }

    [Fact]
    public async Task Cold_route_stops_exact_job_and_reset_cannot_resubmit_or_report_it_as_completed()
    {
        var pin = EnablePublisherPin();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeRuntime(async (_, ct) =>
        {
            observed.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Valid();
        });
        var context = ColdContext();
        using var jobs = ColdJobs(runtime);
        string id = Accepted(CandidateColdDiagnosticWire.Start(_candidate.Key, ColdRequest(pin), jobs, false, context, ColdJson));
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(404, Status(CandidateColdDiagnosticWire.Observe(Guid.NewGuid().ToString("N"), jobs, context, cancel: true)));
        Assert.Equal("Cancelling", Result(CandidateColdDiagnosticWire.Observe(id, jobs, context, cancel: true)).Status);
        Assert.Equal("Cancelled", (await TerminalCold(id, jobs)).Status);
        Assert.True(runtime.Disposed);
        using var reopened = ColdJobs(runtime);
        Assert.Equal("Cancelled", Result(CandidateColdDiagnosticWire.Observe(id, reopened, context, cancel: false)).Status);
        Assert.Equal(1, runtime.Calls);
    }

    [Fact]
    public void Cold_capability_is_absent_without_a_receipt_store_and_bad_receipt_storage_blocks_start()
    {
        var pin = EnablePublisherPin();
        string state = Path.Combine(_root, "state");
        var runtime = new FakeRuntime((_, _) => throw new InvalidOperationException("Must not infer"));
        using var incapable = ColdJobs(runtime, coldStoreAvailable: false);
        var context = ColdContext();
        var result = Assert.IsAssignableFrom<IValueHttpResult>(CandidateColdDiagnosticWire.Capability(incapable, context));
        Assert.False(JsonSerializer.SerializeToElement(result.Value, ColdJson).TryGetProperty("performanceRecipe", out _));
        using var capable = ColdJobs(runtime);
        File.WriteAllText(Path.Combine(state, CandidateColdReceiptStore.FileName), "{}");
        Assert.Equal(503, Status(CandidateColdDiagnosticWire.Start(_candidate.Key, ColdRequest(pin), capable, false, context, ColdJson)));
        Assert.Equal(503, Status(CandidateColdDiagnosticWire.Observe(Guid.NewGuid().ToString("N"), capable, context, cancel: false)));
        Assert.False(runtime.Started);
        Assert.False(File.Exists(Path.Combine(state, CandidateEvaluationJobStore.FileName)));
    }

    private CandidateEvaluationJobService ColdJobs(FakeRuntime runtime, bool coldStoreAvailable = true,
        Func<bool?>? power = null) =>
        new(_catalog, _service, new RejectOrdinaryQuality(), Runner(runtime), CancellationToken.None,
            power ?? (() => false), () => Now, new CandidateEvaluationJobStore(Path.Combine(_root, "state")),
            onCompleted: (_, _, _) => throw new InvalidOperationException("No cold recommendation"),
            coldStore: coldStoreAvailable ? new CandidateColdReceiptStore(Path.Combine(_root, "state")) : null);

    private sealed class RejectOrdinaryQuality : ICandidateTextQualityRunner
    {
        public Task<CandidateTextQualityRunResult> RunAsync(string key, string file, CancellationToken token) =>
            throw new InvalidOperationException("Cold diagnostics must never run quality evaluation.");
    }

    private static JsonSerializerOptions ColdJson { get; } = new(JsonSerializerDefaults.Web);
    private static JsonElement ColdRequest(CandidateEvaluationReviewedPublisherPin pin) => JsonSerializer.SerializeToElement(new
    {
        performanceRecipe = CandidateColdPerformanceRecipe.Id,
        managedFileName = "model.gguf",
        qualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
        evaluationOnly = true,
        reviewedPublisherRevision = pin.Revision,
        reviewedPublisherSha256 = pin.Sha256,
        reviewedPublisherSizeBytes = pin.SizeBytes
    });
    private static DefaultHttpContext ColdContext(string owner = "desktop", bool loopback = true, bool tunneled = false)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
        context.Items["PaRuXOwner"] = owner;
        if (tunneled) context.Items[PaRuX.Server.Tunnel.TunnelBoundaryMiddleware.ItemKey] = true;
        return context;
    }
    private static int? Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
    private static CandidateColdJobStatus Result(IResult result) =>
        Assert.IsType<CandidateColdJobStatus>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
    private static string Accepted(IResult response)
    {
        var result = Assert.IsType<Accepted<CandidateEvaluationJobAccepted>>(response);
        var value = Assert.IsType<CandidateEvaluationJobAccepted>(result.Value);
        Assert.EndsWith("/" + value.JobId + "/cold-diagnostic", result.Location);
        return value.JobId;
    }
    private static async Task<CandidateColdJobStatus> TerminalCold(string id, CandidateEvaluationJobService jobs)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var status = Result(CandidateColdDiagnosticWire.Observe(id, jobs, ColdContext(), cancel: false));
            if (status.CompletedUtc.HasValue) return status;
            await Task.Delay(10, deadline.Token);
        }
    }

    private CandidateTextPerformanceRunner Runner(FakeRuntime runtime, Func<bool>? gaming = null, Func<bool?>? power = null) =>
        new(_service, runtime, gaming ?? (() => false), _catalog, power ?? (() => false));

    private static TextPerformanceCompletion Valid() => new(20, 100, 30, 300, 450, 90);
    private static string Hash(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class FakeRuntime : ITextPerformanceRuntime, ITextPerformanceSession
    {
        private readonly Func<int, CancellationToken, Task<TextPerformanceCompletion>> _measure;
        private int _resolves;
        public bool Available { get; init; } = true;
        public bool Started { get; private set; }
        public bool SupportsColdStart { get; init; } = true;
        public int OrdinaryStarts { get; private set; }
        public int ColdStarts { get; private set; }
        public bool Disposed { get; private set; }
        public int Calls { get; private set; }
        public int ColdCalls { get; private set; }
        public string? ModelPath { get; private set; }
        public Action<int>? OnResolve { get; init; }
        public Func<string?>? Drift { get; set; }
        public FakeRuntime(Func<int, CancellationToken, Task<TextPerformanceCompletion>> measure) => _measure = measure;
        public Task<TextQualityRuntimeSpec?> ResolveAsync(CancellationToken _)
        {
            OnResolve?.Invoke(++_resolves);
            string? drift = Drift?.Invoke();
            return Task.FromResult<TextQualityRuntimeSpec?>(Available ? new("fake-llama-server.exe", "text-vulkan",
                new CandidateEvaluationEnvironment
                {
                    HardwareFingerprint = drift == "hardware" ? "gpu-other" : "gpu-test",
                    RuntimeFingerprint = drift == "runtime" ? "text-vulkan:other" : "text-vulkan:test",
                    BinaryFingerprint = drift == "binary" ? "sha256:other" : "sha256:test",
                    ConfigurationFingerprint = drift == "configuration" ? "sha256:other" : "sha256:test-config",
                    WorkloadFingerprint = drift == "workload" ? "performance-workload-sha256:other"
                        : CandidateTextPerformanceWorkload.WorkloadFingerprint
                }) : null);
        }
        public async Task<TextQualityRuntimeResolution> ResolveForModelAsync(string modelPath, CancellationToken token)
        {
            var candidate = await ResolveAsync(token);
            string launchFingerprint = TextLaunchDescriptor.FingerprintPrefix + new string('a', 64);
            if (candidate is null) return new(null, "actual_launch_unavailable");
            candidate.Environment.ConfigurationFingerprint = launchFingerprint;
            var launch = new EvaluationLaunch([], new Dictionary<string, string>(),
                new TextLaunchDescriptor(1, "text-vulkan", [], [], launchFingerprint, modelPath), modelPath);
            return new(candidate with { Launch = launch }, null);
        }
        public Task<ITextPerformanceSession> StartAsync(TextQualityRuntimeSpec _, string modelPath,
            CancellationToken __)
        {
            OrdinaryStarts++;
            return Open(modelPath);
        }
        public Task<ITextPerformanceSession> StartColdAsync(TextQualityRuntimeSpec _, string modelPath,
            CancellationToken __)
        {
            ColdStarts++;
            if (!SupportsColdStart) throw new CandidateColdChildTransport.Refusal();
            return Open(modelPath);
        }
        private Task<ITextPerformanceSession> Open(string modelPath)
        {
            Started = true; ModelPath = modelPath;
            return Task.FromResult<ITextPerformanceSession>(this);
        }
        public Task<TextPerformanceCompletion> MeasureAsync(CancellationToken cancellationToken) =>
            _measure(++Calls, cancellationToken);
        public Task<TextPerformanceCompletion> MeasureAsync(CandidateColdPerformanceRecipe recipe, CancellationToken cancellationToken)
        {
            Assert.Same(CandidateColdPerformanceRecipe.V1, recipe);
            ColdCalls++;
            return MeasureAsync(cancellationToken);
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
