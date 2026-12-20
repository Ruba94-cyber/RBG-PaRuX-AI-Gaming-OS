using Microsoft.AspNetCore.Http;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateVerifiedDecodeSpeedTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 8, 6, 0, 0, DateTimeKind.Utc);
    private const string FileName = "model.gguf";
    private const string Backend = "text-cuda";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-decode-speed", Guid.NewGuid().ToString("N"));
    private readonly ModelDiscoveryCatalogStore _catalog;
    private readonly CandidateEvidenceStore _ledger;
    private readonly CandidateEvidenceService _service;
    private readonly ModelDiscoveryCandidate _candidate;
    private readonly ModelDownloadProvenance _provenance;
    private readonly RuntimeProbe _runtime;
    private Action? _atObservation;
    private readonly ExecutionProfileStore _profile = new(_ => { });

    private string Models => Path.Combine(_root, "models");
    private string ModelPath => Path.Combine(Models, FileName);

    public CandidateVerifiedDecodeSpeedTests()
    {
        Directory.CreateDirectory(Models);
        byte[] content = Encoding.UTF8.GetBytes("benchmark fixture");
        File.WriteAllBytes(ModelPath, content);
        string digest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        const string repo = "fixture/model";
        const string path = "weights/" + FileName;
        string revision = new('a', 40);
        _candidate = new ModelDiscoveryCandidate
        {
            RepoId = repo, Revision = revision, RepoFilePath = path,
            Key = ModelDiscoveryIdentity.Key(repo, revision, path),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, path),
            DeclaredLicense = "MIT", DeclaredSizeBytes = content.Length, DeclaredSha256 = digest,
            FirstSeenUtc = Now, LastSeenUtc = Now
        };
        _catalog = new ModelDiscoveryCatalogStore(_root);
        _ledger = new CandidateEvidenceStore(_root);
        _service = new CandidateEvidenceService(_catalog, _ledger, Models, () =>
        {
            _atObservation?.Invoke();
            return Now;
        }, () => _profile.RoutingRevision);
        _provenance = new ModelDownloadProvenance
        {
            RepoId = repo, Revision = revision, RepoFilePath = path, PinnedSourceUrl = _candidate.PinnedUrl,
            ModelCardUrl = $"https://huggingface.co/{repo}/tree/{revision}",
            LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = "MIT",
            MetadataObservedUtc = Now.AddMinutes(-1), SizeBytes = content.Length,
            ExpectedSha256 = digest, ComputedSha256 = digest, IntegrityStatus = "verified",
            CompletedUtc = Now, FileLastWriteUtc = File.GetLastWriteTimeUtc(ModelPath)
        };
        SaveCandidate();
        SaveProvenance();
        _runtime = new RuntimeProbe(Plan(ModelPath));
    }

    [Theory]
    [InlineData("model_present", true)]
    [InlineData("model_missing_from_observed_library", false)]
    [InlineData("model_changed_size", false)]
    [InlineData("library_temporarily_unavailable", null)]
    public void Recommendation_recovery_distinguishes_absence_from_an_unavailable_library(string condition, bool? expected)
    {
        CandidateProofSide side = CurrentModelProofSide();
        switch (condition)
        {
            case "model_missing_from_observed_library": File.Delete(ModelPath); break;
            case "model_changed_size": File.AppendAllText(ModelPath, "!"); break;
            case "library_temporarily_unavailable": Directory.Move(Models, Models + "-unavailable"); break;
        }
        Assert.Equal(expected, _service.IsProofSideCurrent(side));
    }

    [Fact]
    public void Recommendation_recovery_does_not_withdraw_a_model_from_an_unsearchable_library()
    {
        // The ACL analogue is a native Windows acceptance case.
        if (OperatingSystem.IsWindows()) return;
        CandidateProofSide side = CurrentModelProofSide();
        UnixFileMode original = File.GetUnixFileMode(Models);
        try
        {
            File.SetUnixFileMode(Models, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            // Privileged runs can use the separate portable missing-library case.
            if (File.Exists(ModelPath)) return;
            Assert.Null(_service.IsProofSideCurrent(side));
        }
        finally { File.SetUnixFileMode(Models, original); }
        Assert.True(_service.IsProofSideCurrent(side));
    }

    private CandidateProofSide CurrentModelProofSide() => new(
        new(_candidate.Provider, _candidate.Key, _candidate.RepoId, _candidate.Revision, _candidate.RepoFilePath!,
            _candidate.PinnedUrl, FileName, _provenance.SizeBytes, _provenance.ExpectedSha256!),
        CandidateUtilityProofDigest.Provenance(_candidate, _provenance), [], "", "");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_speed_uses_the_same_adapter_through_dependency_fingerprinting(bool replaced)
    {
        var facts = new HostEvaluationFacts("fixture", 8, "fixture");
        static GpuInventoryStatus Adapter(long luid) => new()
        {
            Available = true, Source = "dxgi", Adapters =
            [
                new GpuAdapterStatus
                {
                    Index = 0, VendorId = 0x10de, DeviceId = 1, DedicatedVideoMemoryBytes = 16L << 30,
                    DriverVersion = "fixture-driver", DxgiLuid = luid
                }
            ]
        };
        GpuInventoryStatus before = Adapter(42), after = Adapter(replaced ? 43 : 42);
        string durable = EvaluationHardwareFingerprint.Build(before, facts, Backend).Fingerprint;
        Assert.Equal(durable, EvaluationHardwareFingerprint.Build(after, facts, Backend).Fingerprint);
        string directory = Path.Combine(_root, "llama.cpp-b7000-cuda12.4");
        string executable = Path.Combine(directory, LocalAiPaths.LlamaServerExecutable);
        string manifest = "rtv2-sha256:" + new string('2', 64);
        var environment = _runtime.Spec!.Environment;
        environment.HardwareFingerprint = durable;
        environment.RuntimeFingerprint = Backend + ":b7000";
        environment.BinaryFingerprint = manifest;
        AddEvidence(Now, environment: environment);
        int hardwareReads = 0, manifestReads = 0;
        _runtime.VerifyScope = async (_, ct) => await CandidateLaunchHostAttestation.CaptureForSelectionAsync(
            Backend, executable, () => directory,
            () => EvaluationHardwareFingerprint.BuildForShortlist(++hardwareReads == 1 ? before : after,
                facts, Backend, requireDxgi: true),
            (_, _, _) => { manifestReads++; return Task.FromResult(manifest); }, ct) is { } attested
            && attested.HardwareFingerprint == environment.HardwareFingerprint
            && attested.RuntimeFingerprint == environment.RuntimeFingerprint
            && attested.BinaryFingerprint == environment.BinaryFingerprint;
        CandidateDecodeSpeedObservation? result = await Read();
        if (replaced) Assert.Null(result);
        else Assert.Equal(100d, Assert.IsType<CandidateDecodeSpeedObservation>(result).DecodeTokensPerSecond);
        Assert.Equal(2, hardwareReads);
        Assert.Equal(1, manifestReads);
    }

    [Fact]
    public async Task Returns_only_the_latest_verified_scope_matched_decode_observation()
    {
        AddEvidence(Now.AddMinutes(-2));
        AddEvidence(Now.AddMinutes(-1));

        var result = Assert.IsType<CandidateDecodeSpeedObservation>(await Read());
        Assert.Equal(_candidate.Key, result.CandidateKey);
        Assert.Equal(100d, result.DecodeTokensPerSecond);
        Assert.Equal(Now.AddMinutes(-1), result.RecordedUtc);
        Assert.Equal(Now, result.VerifiedUtc);
        Assert.Equal(CandidateTextPerformanceWorkload.Id, result.WorkloadId);
        Assert.Equal(CandidateTextPerformanceWorkload.Version, result.WorkloadVersion);
        Assert.Equal(FileName, result.ManagedFileName);
        Assert.True(result.ReviewedPublisherPin.Matches(_provenance.ExpectedSha256, _provenance.SizeBytes));
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.Serialize(new { status = "measured", observation = result }, web);
        Assert.DoesNotContain(_root, json, StringComparison.Ordinal);
        var cardReply = System.Text.Json.JsonSerializer.Deserialize<PaRuX.Services.DiscoverSpeedRead>(json, web);
        Assert.NotNull(cardReply);
        var card = new PaRuX.Services.DiscoverSpeedTarget(_candidate.Key,
            new(FileName, ModelPath, _provenance.SizeBytes, _provenance.FileLastWriteUtc),
            _candidate.RepoId, _candidate.Revision, _candidate.RepoFilePath, _candidate.PinnedUrl, _provenance.ExpectedSha256!);
        Assert.True(PaRuX.Services.ModelDiscoverPolicy.IsVerifiedSpeedFor(card, cardReply, Now.AddSeconds(-1), Now));
        Assert.False(PaRuX.Services.ModelDiscoverPolicy.IsVerifiedSpeedFor(card with { Sha256 = new string('e', 64) }, cardReply, Now.AddSeconds(-1), Now));
        Assert.Equal(ModelPath, _runtime.ResolvedPath);
    }

    [Fact]
    public async Task A_metadata_only_discovery_refresh_reuses_the_exact_local_measurement()
    {
        _candidate.FirstSeenUtc = Now.AddHours(-2);
        _candidate.LastSeenUtc = Now.AddHours(-1);
        SaveCandidate();
        AddEvidence(Now.AddMinutes(-2));
        var before = Assert.IsType<CandidateDecodeSpeedObservation>(await Read());

        _candidate.LastSeenUtc = Now.AddMinutes(-1);
        SaveCandidate();
        var after = Assert.IsType<CandidateDecodeSpeedObservation>(await Read());

        Assert.Equal(before, after);
        Assert.Equal(ModelPath, _runtime.ResolvedPath);
    }

    [Fact]
    public async Task Equal_time_failed_attempt_evicted_at_capacity_does_not_uncover_a_measured_pass()
    {
        DateTime boundary = Now.AddMinutes(-2);
        AddEvidence(boundary, failed: true);
        CandidateEvidenceLedger ledger = _ledger.Load();
        CandidateEvidenceIdentity identity = ledger.Performance.Single().Identity;
        for (int i = 1; i < CandidateEvidenceStore.MaximumRecordsPerKind; i++)
        {
            CandidatePerformanceEvidence otherEnvironment = CandidateEvidenceServiceTests.Performance(identity);
            otherEnvironment.RecordedUtc = boundary.AddMilliseconds(i);
            otherEnvironment.Environment = Plan(ModelPath).Environment;
            otherEnvironment.Environment.HardwareFingerprint = "hw2-sha256:" + new string('d', 64);
            ledger.Performance.Add(otherEnvironment);
        }
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        File.WriteAllText(Path.Combine(_root, CandidateEvidenceStore.FileName),
            System.Text.Json.JsonSerializer.Serialize(ledger, web));

        AddEvidence(boundary); // The writer prepends and retains only the first 128 sorted rows.
        CandidateEvidenceLedger retained = _ledger.Load();
        Assert.Equal(CandidateEvidenceStore.MaximumRecordsPerKind, retained.Performance.Count);
        Assert.Single(retained.Performance.Where(row => row.RecordedUtc == boundary));
        Assert.Null(await Read());

        AddEvidence(Now.AddMinutes(-1));
        var result = Assert.IsType<CandidateDecodeSpeedObservation>(await Read());
        Assert.Equal(Now.AddMinutes(-1), result.RecordedUtc);
    }

    [Theory]
    [InlineData("missing_provider_digest")]
    [InlineData("different_provider_digest")]
    [InlineData("different_provider_size")]
    [InlineData("unverified_transfer")]
    [InlineData("same_size_replacement")]
    public async Task Missing_or_different_pin_or_bytes_never_reach_the_runtime_probe(string change)
    {
        AddEvidence(Now);
        switch (change)
        {
            case "missing_provider_digest": _candidate.DeclaredSha256 = null; SaveCandidate(); break;
            case "different_provider_digest": _candidate.DeclaredSha256 = new string('b', 64); SaveCandidate(); break;
            case "different_provider_size": _candidate.DeclaredSizeBytes++; SaveCandidate(); break;
            case "unverified_transfer":
                _provenance.IntegrityStatus = "unavailable"; _provenance.ExpectedSha256 = null; SaveProvenance(); break;
            case "same_size_replacement":
                DateTime stamp = File.GetLastWriteTimeUtc(ModelPath);
                File.WriteAllBytes(ModelPath, new byte[(int)_provenance.SizeBytes]);
                File.SetLastWriteTimeUtc(ModelPath, stamp);
                break;
        }
        Assert.Null(await Read());
        Assert.Null(_runtime.ResolvedPath);
    }

    [Theory]
    [InlineData("hardware")]
    [InlineData("binary")]
    [InlineData("build")]
    [InlineData("launch_scope")]
    [InlineData("workload")]
    [InlineData("another_file")]
    [InlineData("unavailable_launch")]
    public async Task Launch_and_environment_must_be_current_and_exact(string change)
    {
        AddEvidence(Now);
        TextQualityRuntimeSpec planned = _runtime.Spec!;
        switch (change)
        {
            case "hardware": planned.Environment.HardwareFingerprint = "hw2-sha256:" + new string('3', 64); break;
            case "binary": planned.Environment.BinaryFingerprint = "rtv2-sha256:" + new string('4', 64); break;
            case "build": planned.Environment.RuntimeFingerprint = Backend + ":fixture-v2"; break;
            case "launch_scope": _runtime.Spec = Plan(ModelPath, "8192"); break;
            case "workload": planned.Environment.WorkloadFingerprint = "different-workload"; break;
            case "another_file": _runtime.Spec = Plan(Path.Combine(Models, "another.gguf")); break;
            case "unavailable_launch": _runtime.Spec = planned with { Launch = null }; break;
        }
        Assert.Null(await Read());
    }

    [Fact]
    public async Task Ambiguous_or_failed_latest_observation_does_not_fall_back_to_an_older_pass()
    {
        AddEvidence(Now.AddMinutes(-2));
        AddEvidence(Now.AddMinutes(-1));
        AddEvidence(Now.AddMinutes(-1));
        Assert.Null(await Read());

        AddEvidence(Now, failed: true);
        Assert.Null(await Read());
    }

    [Fact]
    public async Task Latest_exact_cap_hit_is_not_replaced_with_older_uncensored_speed()
    {
        AddEvidence(Now.AddMinutes(-2));
        AddEvidence(Now.AddMinutes(-1), capped: true);
        var result = Assert.IsType<CandidateDecodeSpeedObservation>(await Read());
        Assert.Equal("censored", result.Status);
        Assert.Null(result.DecodeTokensPerSecond);
        Assert.Equal(Now.AddMinutes(-1), result.RecordedUtc);
        Assert.Equal(Now, result.VerifiedUtc);
        Assert.True(result.ReviewedPublisherPin.Matches(_provenance.ExpectedSha256, _provenance.SizeBytes));
        Assert.Equal(ModelPath, _runtime.ResolvedPath);
    }

    [Fact]
    public async Task Rechecks_the_publisher_pin_and_ledger_after_runtime_planning()
    {
        AddEvidence(Now.AddMinutes(-1));
        _runtime.DuringPlan = () => { _candidate.DeclaredSha256 = null; SaveCandidate(); };
        Assert.Null(await Read());

        _candidate.DeclaredSha256 = _provenance.ExpectedSha256;
        SaveCandidate();
        _runtime.DuringPlan = () => AddEvidence(Now, failed: true);
        Assert.Null(await Read());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Final_observation_uses_the_latest_committed_attempt_without_falling_back(bool failed)
    {
        AddEvidence(Now.AddMinutes(-1));
        _atObservation = () =>
        {
            _atObservation = null;
            AddEvidence(Now, failed);
        };

        CandidateDecodeSpeedObservation? result = await Read();
        Assert.Null(_atObservation);
        if (failed)
            Assert.Null(result);
        else
            Assert.Equal(Now, Assert.IsType<CandidateDecodeSpeedObservation>(result).RecordedUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Profile_revision_change_retires_the_planned_measurement_even_if_restored(bool afterPlan)
    {
        AddEvidence(Now);
        void ChangeProfile()
        {
            _profile.SetQuality(ExecutionQualityProfile.Fast);
            _profile.SetQuality(ExecutionQualityProfile.Balanced);
        }
        if (afterPlan) _atObservation = ChangeProfile;
        else _runtime.DuringPlan = ChangeProfile;

        Assert.Null(await Read());
        _atObservation = null;
        _runtime.DuringPlan = null;
        Assert.NotNull(await Read());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refuses_a_different_reviewed_pin_with_the_same_candidate_key_and_file(bool changeDigest)
    {
        AddEvidence(Now);
        string currentHash = _provenance.ExpectedSha256!;
        string reviewedHash = changeDigest
            ? new string(currentHash[0] == '0' ? '1' : '0', 64) : currentHash;
        long reviewedSize = _provenance.SizeBytes + (changeDigest ? 0 : 1);

        Assert.Null(await _service.TryReadVerifiedDecodeSpeedAsync(
            _candidate.Key, FileName, reviewedHash, reviewedSize, _runtime, CancellationToken.None));
        Assert.Null(_runtime.ResolvedPath);
        Assert.NotNull(await Read());
    }

    [Theory]
    [InlineData("feature-extraction", false)]
    [InlineData("sentence-similarity", true)]
    [InlineData("text-ranking", true)]
    public async Task Current_publisher_task_can_retire_existing_general_chat_speed_without_changing_the_file(
        string incompatiblePipeline, bool duringPlan)
    {
        _candidate.DeclaredPipelineTag = "text-generation";
        SaveCandidate();
        AddEvidence(Now);
        void ChangeTask()
        {
            _candidate.DeclaredPipelineTag = incompatiblePipeline;
            SaveCandidate();
        }

        if (duringPlan) _runtime.DuringPlan = ChangeTask;
        else ChangeTask();

        Assert.Null(await Read());
        if (!duringPlan) Assert.Null(_runtime.ResolvedPath);
        _runtime.DuringPlan = null;
        _candidate.DeclaredPipelineTag = "text-generation";
        SaveCandidate();
        Assert.NotNull(await Read());
    }

    [Theory]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(1, false, true)]
    public async Task A_performance_retention_loss_withholds_the_saved_speed(int mask, bool duringPlan, bool expected)
    {
        AddEvidence(Now);
        void Mark()
        {
            CandidateEvidenceLedger ledger = _ledger.Load();
            ledger.SchemaVersion = 2;
            ledger.RetentionLossMask = mask;
            var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            File.WriteAllText(Path.Combine(_root, CandidateEvidenceStore.FileName),
                System.Text.Json.JsonSerializer.Serialize(ledger, web));
        }
        if (duringPlan) _runtime.DuringPlan = Mark;
        else Mark();
        CandidateDecodeSpeedObservation? speed = await Read();
        Assert.Equal(expected, speed is not null);
        if (!expected && !duringPlan) Assert.Null(_runtime.ResolvedPath);
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated_without_returning_a_measurement()
    {
        AddEvidence(Now);
        using var cts = new CancellationTokenSource();
        _runtime.DuringPlan = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(cts.Token));
    }

    public static IEnumerable<object[]> VerifiedSpeedNameCases()
    {
        yield return ["wrong_spelling"];
        // Only Linux supplies the distinct case alias during a held read.
        // The ordinary Windows directory is case-insensitive, so that situation
        // is not claimed to have been exercised there.
        if (OperatingSystem.IsLinux())
        {
            yield return ["before_read"];
            yield return ["during_planning"];
            yield return ["during_final_observation"];
        }
    }

    [Theory]
    [MemberData(nameof(VerifiedSpeedNameCases))]
    public async Task Verified_speed_refuses_ambiguous_case_alias_without_changing_the_exact_control(string when)
    {
        string alias = Path.Combine(Models, "MODEL.GGUF");
        AddEvidence(Now);
        void AddAlias() => File.Copy(ModelPath, alias);
        switch (when)
        {
            case "wrong_spelling": RewriteSpelling(ModelPath, alias); break;
            case "before_read": AddAlias(); break;
            case "during_planning": _runtime.DuringPlan = AddAlias; break;
            case "during_final_observation": _atObservation = AddAlias; break;
        }

        Assert.Null(await Read());
        if (when is "before_read" or "wrong_spelling") Assert.Null(_runtime.ResolvedPath);
        else Assert.Equal(ModelPath, _runtime.ResolvedPath);
        _runtime.DuringPlan = null;
        _atObservation = null;
        if (when == "wrong_spelling") RewriteSpelling(alias, ModelPath);
        else File.Delete(alias);

        CandidateDecodeSpeedObservation? accepted = await Read();
        Assert.NotNull(accepted);
        Assert.Equal(FileName, accepted.ManagedFileName);
        Assert.Equal(_provenance.ComputedSha256, accepted.ReviewedPublisherPin?.Sha256);
    }

    private static void RewriteSpelling(string from, string to)
    {
        string intermediate = from + ".fixture";
        File.Move(from, intermediate);
        File.Move(intermediate, to);
    }

    [Fact]
    public async Task Verified_speed_endpoint_withholds_evidence_for_an_ambiguous_installed_name_before_planning()
    {
        AddEvidence(Now);
        var endpoint = typeof(CandidateUtilityEndpoints).GetMethod("ReadVerifiedSpeedAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(endpoint);
        string alias = Path.Combine(Models, "MODEL.GGUF");
        bool canCreateDistinctAlias = !File.Exists(alias);
        if (canCreateDistinctAlias) File.Copy(ModelPath, alias);
        else RewriteSpelling(ModelPath, alias);
        Assert.Equal("unavailable", await ReadEndpoint());
        Assert.Null(_runtime.ResolvedPath);
        if (canCreateDistinctAlias) File.Delete(alias);
        else RewriteSpelling(alias, ModelPath);

        Assert.Equal("measured", await ReadEndpoint());
        Assert.Equal(ModelPath, _runtime.ResolvedPath);

        async Task<string?> ReadEndpoint()
        {
            using var gate = new SemaphoreSlim(1);
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = "desktop";
            context.Request.ContentType = "application/json";
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                candidateKey = _candidate.Key,
                managedFileName = FileName,
                reviewedPublisherSha256 = _provenance.ComputedSha256,
                reviewedPublisherSizeBytes = _provenance.SizeBytes
            });
            using var stream = new MemoryStream(body);
            context.Request.Body = stream;
            context.Request.ContentLength = body.Length;
            var result = await Assert.IsAssignableFrom<Task<IResult>>(endpoint.Invoke(null,
                [context, gate, _service, _runtime, (Func<bool>)(() => false), CancellationToken.None]));
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            return JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value)
                .GetProperty("status").GetString();
        }
    }

    [Theory]
    [InlineData(FileAttributes.Normal, true)]
    [InlineData(FileAttributes.Archive, true)]
    [InlineData(FileAttributes.Offline, false)]
    [InlineData(FileAttributes.Device, false)]
    [InlineData(FileAttributes.Directory, false)]
    [InlineData(FileAttributes.ReparsePoint, false)]
    [InlineData((FileAttributes)0x00040000, false)] // RecallOnOpen
    [InlineData((FileAttributes)0x00400000, false)] // RecallOnDataAccess
    public void Verified_speed_reuses_the_same_ordinary_file_attribute_rule_without_opening_a_placeholder(
        FileAttributes flags, bool ordinary) =>
        Assert.Equal(ordinary, CandidateEvidenceService.IsOrdinaryReviewedManagedFileAttributes(flags));

    private Task<CandidateDecodeSpeedObservation?> Read(CancellationToken ct = default) =>
        _service.TryReadVerifiedDecodeSpeedAsync(_candidate.Key, FileName, _provenance.ComputedSha256!, _provenance.SizeBytes, _runtime, ct);

    private void SaveCandidate() => _catalog.Save(new ModelDiscoveryCatalog { Candidates = new() { _candidate } });
    private void SaveProvenance() => ModelDownloadProvenanceManifestStore.Upsert(Models, FileName, _provenance);

    private void AddEvidence(DateTime at, bool failed = false, bool capped = false, CandidateEvaluationEnvironment? environment = null)
    {
        CandidateEvidenceIdentity identity = Assert.IsType<CandidateEvidenceIdentity>(
            _service.TryCaptureProvenanceSnapshot(_candidate.Key, FileName));
        var evidence = CandidateEvidenceServiceTests.Performance(identity);
        evidence.Environment = environment ?? Plan(ModelPath).Environment;
        evidence.RecordedUtc = at;
        if (failed)
        {
            evidence.ExecutionStatus = "Failed";
            evidence.Completed = false;
            evidence.Repetitions = 0;
            evidence.TokenCount = 0;
            evidence.Metrics.Clear();
            evidence.Samples.Clear();
        }
        if (capped)
        {
            var final = evidence.Samples[^1];
            final.FinishReason = "length";
            final.GeneratedTokens = CandidateTextPerformanceWorkload.MaximumGeneratedTokens;
            evidence.TokenCount = evidence.Samples.Sum(sample => (long)sample.GeneratedTokens);
            evidence.Metrics.Single(item => item.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId).Value =
                1000d * evidence.TokenCount / evidence.Samples.Sum(sample => sample.DecodeMilliseconds);
        }
        _ledger.AddPerformance(evidence);
    }

    private static TextQualityRuntimeSpec Plan(string path, string context = "4096")
    {
        string[] args = { "--model", path, "--ctx-size", context };
        var env = new Dictionary<string, string>();
        TextLaunchDescriptor descriptor = TextLaunchDescriptor.Create(Backend, args, env).Descriptor!;
        return new TextQualityRuntimeSpec("fixture-runtime", Backend, new CandidateEvaluationEnvironment
        {
            HardwareFingerprint = "hw2-sha256:" + new string('1', 64),
            RuntimeFingerprint = Backend + ":fixture-v1",
            BinaryFingerprint = "rtv2-sha256:" + new string('2', 64),
            ConfigurationFingerprint = descriptor.Fingerprint,
            WorkloadFingerprint = CandidateTextPerformanceWorkload.WorkloadFingerprint
        }, new EvaluationLaunch(args, env, descriptor, path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class RuntimeProbe(TextQualityRuntimeSpec initial) : ITextPerformanceRuntime
    {
        internal TextQualityRuntimeSpec? Spec = initial;
        internal Action? DuringPlan;
        internal Func<string, CancellationToken, Task<bool>>? VerifyScope;
        internal string? ResolvedPath;

        public async Task<TextQualityRuntimeResolution> ResolveForVerifiedSpeedReadAsync(string modelPath, CancellationToken ct)
        {
            if (VerifyScope is { } observe && !await observe(modelPath, ct))
                return new(null, "host_attestation_unavailable");
            return await ResolveForModelAsync(modelPath, ct);
        }

        public Task<TextQualityRuntimeResolution> ResolveForModelAsync(string modelPath, CancellationToken ct)
        {
            ResolvedPath = modelPath;
            DuringPlan?.Invoke();
            return Task.FromResult(new TextQualityRuntimeResolution(Spec, null));
        }

        public Task<TextQualityRuntimeSpec?> ResolveAsync(CancellationToken ct) =>
            throw new InvalidOperationException("The legacy evaluator must not be used.");

        public Task<ITextPerformanceSession> StartAsync(TextQualityRuntimeSpec spec, string modelPath, CancellationToken ct) =>
            throw new InvalidOperationException("An evidence read never starts inference.");
    }
}
