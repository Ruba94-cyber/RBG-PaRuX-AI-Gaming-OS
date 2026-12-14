using PaRuX.Contracts;
using PaRuX.Server;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvidenceStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-candidate-ledger", Guid.NewGuid().ToString("N"));
    private CandidateEvidenceStore Store => new(_directory);
    private string PathToLedger => Path.Combine(_directory, CandidateEvidenceStore.FileName);

    [Fact]
    public void MissingStoreIsEmptyAndRecordsPersistAcrossStoreInstances()
    {
        Assert.Empty(Store.Load().Quality);
        CandidateEvidenceIdentity identity = Identity();
        Store.AddQuality(CandidateEvidenceServiceTests.Quality(identity));
        Store.AddPerformance(CandidateEvidenceServiceTests.Performance(identity));
        CandidateEvidenceLedger restarted = Store.Load();
        Assert.Equal(1, restarted.SchemaVersion);
        Assert.Single(restarted.Quality);
        Assert.Single(restarted.Performance);
        Assert.Equal(identity.LocalSha256, restarted.Quality[0].Identity.LocalSha256);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Publication_does_not_replace_a_same_length_revision_observed_after_preparation(bool quality)
    {
        CandidateQualityEvidence prior = CandidateEvidenceServiceTests.Quality(Identity());
        Store.AddQuality(prior);
        string before = File.ReadAllText(PathToLedger);
        string nextId = Guid.NewGuid().ToString("N");
        string changed = before.Replace(prior.InvocationId, nextId, StringComparison.Ordinal);
        Assert.NotEqual(before, changed);
        Assert.Equal(before.Length, changed.Length);
        DateTime fileTime = File.GetLastWriteTimeUtc(PathToLedger);
        bool ReplaceBase()
        {
            File.WriteAllText(PathToLedger, changed);
            File.SetLastWriteTimeUtc(PathToLedger, fileTime);
            return true;
        }

        bool result = quality ? Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity()), ReplaceBase)
            : Store.TryAddPerformance(CandidateEvidenceServiceTests.Performance(Identity()), ReplaceBase);
        Assert.False(result);
        Assert.Equal(changed, File.ReadAllText(PathToLedger));
        Assert.Equal(nextId, Assert.Single(Store.Load().Quality).InvocationId);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Publication_does_not_overwrite_newly_present_or_restore_removed_ledger(bool appears)
    {
        const string alternate = """{"schemaVersion":2,"retentionLossMask":2,"quality":[],"performance":[]}""";
        if (!appears) Store.AddQuality(CandidateEvidenceServiceTests.Quality(Identity()));
        Assert.False(Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity()), () =>
        {
            if (appears) File.WriteAllText(PathToLedger, alternate);
            else File.Delete(PathToLedger);
            return true;
        }));
        if (appears) Assert.Equal(alternate, File.ReadAllText(PathToLedger));
        else Assert.False(File.Exists(PathToLedger));
    }

    [Fact]
    public void Marker_only_publication_cannot_replace_a_changed_ledger()
    {
        const int boundary = 2 * 1024 * 1024;
        CandidateQualityEvidence prior = CandidateEvidenceServiceTests.Quality(Identity());
        prior.RecordVersion = 1;
        var seed = new CandidateEvidenceLedger { Quality = [prior] };
        string Serialize() => JsonSerializer.Serialize(seed, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { WriteIndented = true });
        int initial = Serialize().Length;
        prior.Cases[0].FinishReason = new string('a', boundary - initial - 512 + prior.Cases[0].FinishReason.Length);
        Directory.CreateDirectory(_directory);
        string before = Serialize();
        Assert.Equal(boundary - 512, before.Length);
        File.WriteAllText(PathToLedger, before);
        prior.Cases[0].FinishReason = "b" + prior.Cases[0].FinishReason[1..];
        string changed = Serialize();
        int callbackCount = 0;
        Assert.False(Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity()), () =>
        {
            callbackCount++;
            File.WriteAllText(PathToLedger, changed);
            return true;
        }));
        Assert.Equal(1, callbackCount);
        Assert.Equal(changed, File.ReadAllText(PathToLedger));
        Assert.Equal(0, Store.Load().RetentionLossMask);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void Directory_at_the_ledger_path_is_not_missing_evidence()
    {
        Directory.CreateDirectory(PathToLedger);
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Throws<InvalidDataException>(() => Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity()),
            () => throw new InvalidOperationException("The writer must not prepare a replacement.")));
        Assert.True(Directory.Exists(PathToLedger));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Final_fence_runs_after_the_unchanged_base_observation_and_before_publication(bool quality, bool baseChanges)
    {
        CandidateQualityEvidence prior = CandidateEvidenceServiceTests.Quality(Identity());
        Store.AddQuality(prior);
        string before = File.ReadAllText(PathToLedger);
        string expected = baseChanges ? before.Replace(prior.InvocationId, Guid.NewGuid().ToString("N"),
            StringComparison.Ordinal) : before;
        var calls = new List<string>();
        bool BeforeCheck()
        {
            calls.Add("prepared");
            if (baseChanges) File.WriteAllText(PathToLedger, expected);
            return true;
        }
        bool RefuseAtMove()
        {
            calls.Add("final-fence");
            Assert.Equal(before, File.ReadAllText(PathToLedger));
            Assert.Single(Directory.GetFiles(_directory, "*.tmp"));
            return false;
        }

        Assert.False(quality ? Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity()), BeforeCheck, RefuseAtMove)
            : Store.TryAddPerformance(CandidateEvidenceServiceTests.Performance(Identity()), BeforeCheck, RefuseAtMove));
        Assert.Equal(baseChanges ? new[] { "prepared" } : ["prepared", "final-fence"], calls);
        Assert.Equal(expected, File.ReadAllText(PathToLedger));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":2,\"quality\":[],\"performance\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"quality\":null,\"performance\":[]}")]
    public void MalformedOrFutureStoreCannotBeReadOrOverwritten(string json)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, json);
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(CandidateEvidenceServiceTests.Quality(Identity())));
        Assert.Equal(json, File.ReadAllText(PathToLedger));
    }

    [Theory]
    [InlineData(true, "schemaVersion", "2")]
    [InlineData(true, "SCHEMAVERSION", "2")]
    [InlineData(true, "QUALITY", "null")]
    [InlineData(false, "completed", "false")]
    [InlineData(false, "COMPLETED", "false")]
    public void Ambiguous_ledger_fields_are_never_read_or_rewritten(bool root, string alias, string value)
    {
        CandidateQualityEvidence stored = CandidateEvidenceServiceTests.Quality(Identity());
        const string canonical = "\"completed\":true";
        string json = JsonSerializer.Serialize(new CandidateEvidenceLedger { Quality = [stored] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        string input = root
            ? json.Insert(1, JsonSerializer.Serialize(alias) + ":" + value + ",")
            : json.Replace(canonical, JsonSerializer.Serialize(alias) + ":" + value + "," + canonical,
                StringComparison.Ordinal);
        Assert.NotEqual(json, input);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, input);
        byte[] before = File.ReadAllBytes(PathToLedger);

        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(CandidateEvidenceServiceTests.Quality(Identity())));
        Assert.Throws<InvalidDataException>(() => Store.TryAddPerformance(CandidateEvidenceServiceTests.Performance(Identity()),
            () => throw new InvalidOperationException("The writer must not prepare a replacement.")));
        Assert.Equal(before, File.ReadAllBytes(PathToLedger));
    }

    [Theory]
    [InlineData("quality")]
    [InlineData("Quality")]
    public void A_second_quality_collection_cannot_erase_a_valid_cancelled_attempt(string alias)
    {
        CandidateQualityEvidence cancelled = CandidateEvidenceServiceTests.Quality(Identity());
        cancelled.Completed = false;
        cancelled.Cancelled = true;
        cancelled.ExecutionStatus = "Cancelled";
        Store.AddQuality(cancelled);
        Assert.True(Assert.Single(Store.Load().Quality).Cancelled);

        string json = File.ReadAllText(PathToLedger);
        string replacement = JsonSerializer.Serialize(new[] { CandidateEvidenceServiceTests.Quality(Identity()) },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        string input = json.Insert(json.LastIndexOf('}'), "," + JsonSerializer.Serialize(alias) + ":" + replacement);
        File.WriteAllText(PathToLedger, input);
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Equal(input, File.ReadAllText(PathToLedger));
    }

    [Fact]
    public void A_unique_legacy_nested_property_spelling_remains_readable()
    {
        CandidateQualityEvidence stored = CandidateEvidenceServiceTests.Quality(Identity());
        string json = JsonSerializer.Serialize(new CandidateEvidenceLedger { Quality = [stored] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        string input = json.Replace("\"completed\":true", "\"Completed\":true", StringComparison.Ordinal);
        Assert.NotEqual(json, input);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, input);

        Assert.True(Assert.Single(Store.Load().Quality).Completed);
    }

    [Theory]
    [InlineData(2, 1, 2)]
    [InlineData(1, 3, 1)]
    public void Snapshot_size_changes_are_refused_with_bounded_reads(int actual, int advertised, int consumed)
    {
        using var stream = new LedgerReadFixture(actual, advertised);
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.ReadLedgerText(stream));
        Assert.Equal(consumed, stream.Position);
    }

    [Fact]
    public void Ledger_reads_the_limit_rejects_larger_files_and_preserves_legacy_bom()
    {
        const int boundary = 2 * 1024 * 1024;
        const string empty = """{"schemaVersion":1,"quality":[],"performance":[]}""";
        Directory.CreateDirectory(_directory);
        string padded = empty.PadRight(boundary);
        File.WriteAllText(PathToLedger, padded);
        Assert.Empty(Store.Load().Quality);
        File.AppendAllText(PathToLedger, " ");
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Equal(boundary + 1, new FileInfo(PathToLedger).Length);

        File.WriteAllText(PathToLedger, empty, System.Text.Encoding.Unicode);
        Assert.Empty(Store.Load().Performance);
    }

    private sealed class LedgerReadFixture(int actual, int advertised) : MemoryStream(new byte[actual], writable: false)
    {
        public override long Length => advertised;
    }

    [Fact]
    public void Invalid_UTF8_cannot_be_interpreted_as_a_larger_replacement_string()
    {
        CandidateQualityEvidence prior = CandidateEvidenceServiceTests.Quality(Identity());
        prior.RecordVersion = 1;
        prior.Cases[0].FinishReason = "encoding-probe";
        Directory.CreateDirectory(_directory);
        string json = JsonSerializer.Serialize(new CandidateEvidenceLedger { Quality = [prior] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
        int start = json.IndexOf("encoding-probe", StringComparison.Ordinal);
        Assert.True(start > 0);
        bytes[start] = 0xff;
        File.WriteAllBytes(PathToLedger, bytes);
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Throws<InvalidDataException>(() => Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity())));
        Assert.Equal(bytes, File.ReadAllBytes(PathToLedger));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public void Byte_retention_marks_only_the_refused_kind_and_preserves_prior_rows(bool quality, int expectedMask)
    {
        const int boundary = 2 * 1024 * 1024;
        CandidateEvidenceIdentity firstIdentity = Identity();
        CandidateQualityEvidence prior = CandidateEvidenceServiceTests.Quality(firstIdentity);
        prior.RecordVersion = 1; // Retained structural-only history can carry longer metadata.
        var existing = new CandidateEvidenceLedger { Quality = [prior] };
        string Serialize() => JsonSerializer.Serialize(existing, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { WriteIndented = true });
        int initial = Serialize().Length;
        prior.Cases[0].FinishReason = new string('a', boundary - initial - 512 + prior.Cases[0].FinishReason.Length);
        Directory.CreateDirectory(_directory);
        string seed = Serialize();
        Assert.Equal(boundary - 512, seed.Length);
        File.WriteAllText(PathToLedger, seed);
        Assert.False(CandidateEvidenceStore.QualityAccountingWasBounded(Store.Load()));
        CandidateEvidenceIdentity nextIdentity = Identity();
        CandidateQualityEvidence nextQuality = CandidateEvidenceServiceTests.Quality(nextIdentity);
        CandidatePerformanceEvidence nextPerformance = CandidateEvidenceServiceTests.Performance(nextIdentity);
        bool Submit(Func<bool> authorize) => quality ? Store.TryAddQuality(nextQuality, authorize)
            : Store.TryAddPerformance(nextPerformance, authorize);
        int checks = 0;
        Assert.False(Submit(() => { checks++; return false; }));
        Assert.Equal(1, checks);
        Assert.Equal(seed, File.ReadAllText(PathToLedger));
        Assert.False(Submit(() => { checks++; return true; }));
        Assert.Equal(2, checks);

        CandidateEvidenceLedger reloaded = Store.Load();
        Assert.Equal(2, reloaded.SchemaVersion);
        Assert.Equal(expectedMask, reloaded.RetentionLossMask);
        Assert.Equal(quality, CandidateEvidenceStore.QualityAccountingWasBounded(reloaded));
        Assert.Equal(!quality, CandidateEvidenceStore.PerformanceAccountingWasBounded(reloaded));
        Assert.Equal(prior.Cases[0].FinishReason, Assert.Single(reloaded.Quality).Cases[0].FinishReason);
        Assert.Empty(reloaded.Performance);
        Assert.False(quality ? Store.TryAddPerformance(nextPerformance, () => true)
            : Store.TryAddQuality(nextQuality));
        Assert.Equal(3, Store.Load().RetentionLossMask);
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16")]
    [InlineData("utf32be")]
    public void A_sparse_historical_row_keeps_its_raw_shape_when_recording_loss(string format)
    {
        const int boundary = 2 * 1024 * 1024;
        CandidateQualityEvidence prior = CandidateEvidenceServiceTests.Quality(Identity());
        prior.RecordVersion = 1;
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var root = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(
            new CandidateEvidenceLedger { Quality = [prior] }, wire))!.AsObject();
        var legacy = root["quality"]![0]!.AsObject();
        legacy.Remove("qualityProfileId");
        legacy.Remove("qualityProfileVersion");
        legacy.Remove("qualityProfileSha256");
        legacy.Remove("environment");
        legacy.Remove("executionStatus");
        legacy.Remove("externalFallbackUsed");
        legacy["legacyMetadata"] = "untouched";
        var firstCase = legacy["cases"]![0]!.AsObject();
        System.Text.Encoding encoding = format switch
        {
            "utf16" => System.Text.Encoding.Unicode,
            "utf32be" => new System.Text.UTF32Encoding(true, true),
            _ => new System.Text.UTF8Encoding(false)
        };
        int room = boundary - 192 - encoding.Preamble.Length - encoding.GetByteCount(root.ToJsonString());
        string padding = new('a', room / encoding.GetByteCount("a"));
        firstCase["finishReason"] = "stop" + padding;
        string json = root.ToJsonString();
        // A legacy wide-encoded file can contain unescaped Unicode whose
        // normal escaped serializer projection is larger than the original.
        if (format != "utf8") json = json.Replace(padding, new string('Ω', padding.Length), StringComparison.Ordinal);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, json, encoding);
        Assert.False(CandidateEvidenceStore.QualityAccountingWasBounded(Store.Load()));
        CandidateQualityEvidence next = CandidateEvidenceServiceTests.Quality(Identity());
        Assert.False(Store.TryAddQuality(next, () => true));
        Assert.Equal(1, Store.Load().RetentionLossMask);
        using var saved = JsonDocument.Parse(File.ReadAllText(PathToLedger));
        using var original = JsonDocument.Parse(json);
        Assert.Equal(original.RootElement.GetProperty("quality").GetRawText(),
            saved.RootElement.GetProperty("quality").GetRawText());
        Assert.True(new FileInfo(PathToLedger).Length <= boundary);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"quality":[],"performance":[]}""")]
    [InlineData("""{"schemaVersion":1,"retentionLossMask":1,"quality":[],"performance":[]}""")]
    [InlineData("""{"schemaVersion":2,"RetentionLossMask":1,"quality":[],"performance":[]}""")]
    [InlineData("""{"schemaVersion":2,"retentionLossMask":"1","quality":[],"performance":[]}""")]
    [InlineData("""{"schemaVersion":2,"retentionLossMask":4,"quality":[],"performance":[]}""")]
    public void Invalid_retention_markers_do_not_get_rewritten(string json)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, json);
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Throws<InvalidDataException>(() => Store.TryAddQuality(CandidateEvidenceServiceTests.Quality(Identity())));
        Assert.Equal(json, File.ReadAllText(PathToLedger));
    }

    [Fact]
    public void A_legacy_file_without_marker_reserve_cannot_become_complete_on_reopen()
    {
        const int boundary = 2 * 1024 * 1024;
        const string empty = """{"schemaVersion":1,"quality":[],"performance":[]}""";
        string seed = empty.PadRight(boundary);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, seed);
        CandidateEvidenceLedger prior = Store.Load();
        Assert.True(CandidateEvidenceStore.QualityAccountingWasBounded(prior));
        Assert.True(CandidateEvidenceStore.PerformanceAccountingWasBounded(prior));
        CandidateQualityEvidence accepted = CandidateEvidenceServiceTests.Quality(Identity());
        Assert.False(Store.TryAddQuality(accepted, () => false));
        Assert.Equal(seed, File.ReadAllText(PathToLedger));
        Assert.True(Store.TryAddQuality(accepted));
        CandidateEvidenceLedger reloaded = Store.Load();
        Assert.Equal(3, reloaded.RetentionLossMask);
        Assert.True(CandidateEvidenceStore.QualityAccountingWasBounded(reloaded));
        Assert.True(CandidateEvidenceStore.PerformanceAccountingWasBounded(reloaded));
    }

    [Fact]
    public void A_later_successful_append_cannot_clear_a_retained_loss()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, """{"schemaVersion":2,"retentionLossMask":1,"quality":[],"performance":[]}""");
        CandidateQualityEvidence accepted = CandidateEvidenceServiceTests.Quality(Identity());
        Assert.True(Store.TryAddQuality(accepted));
        CandidateEvidenceLedger reloaded = Store.Load();
        Assert.Equal(1, reloaded.RetentionLossMask);
        Assert.True(CandidateEvidenceStore.QualityAccountingWasBounded(reloaded));
        Assert.False(CandidateEvidenceStore.PerformanceAccountingWasBounded(reloaded));
        Assert.Equal(accepted.InvocationId, Assert.Single(reloaded.Quality).InvocationId);
    }

    [Fact]
    public void RetentionKeepsNewestBoundedEvidenceAcrossRestart()
    {
        CandidateEvidenceIdentity identity = Identity();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
        for (int index = 0; index <= CandidateEvidenceStore.MaximumRecordsPerKind; index++)
        {
            CandidateQualityEvidence quality = CandidateEvidenceServiceTests.Quality(identity);
            quality.RecordedUtc = start.AddSeconds(index);
            Store.AddQuality(quality);
        }
        CandidateEvidenceLedger ledger = Store.Load();
        Assert.Equal(CandidateEvidenceStore.MaximumRecordsPerKind, ledger.Quality.Count);
        Assert.Equal(start.AddSeconds(CandidateEvidenceStore.MaximumRecordsPerKind), ledger.Quality[0].RecordedUtc);
        Assert.DoesNotContain(ledger.Quality, item => item.RecordedUtc == start);
    }

    [Theory]
    [InlineData(true, false, -1, false)]
    [InlineData(true, false, 0, true)]
    [InlineData(true, false, 1, true)]
    [InlineData(true, true, -1, true)]
    [InlineData(false, false, -1, false)]
    [InlineData(false, false, 0, true)]
    [InlineData(false, false, 1, true)]
    [InlineData(false, true, -1, true)]
    public void A_run_is_saved_only_when_that_exact_record_survives_retention(bool qualityRun, bool belowCap, int offset, bool expected)
    {
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc);
        int count = CandidateEvidenceStore.MaximumRecordsPerKind - (belowCap ? 1 : 0);
        CandidateEvidenceIdentity identity = Identity();
        var previous = new CandidateEvidenceLedger();
        for (int index = 0; index < count; index++)
        {
            if (qualityRun)
            {
                CandidateQualityEvidence quality = CandidateEvidenceServiceTests.Quality(identity);
                quality.RecordedUtc = start.AddSeconds(index);
                previous.Quality.Add(quality);
            }
            else
            {
                CandidatePerformanceEvidence performance = CandidateEvidenceServiceTests.Performance(identity);
                performance.RecordedUtc = start.AddSeconds(index);
                previous.Performance.Add(performance);
            }
        }
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, JsonSerializer.Serialize(previous, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        byte[] before = File.ReadAllBytes(PathToLedger);
        DateTime submittedUtc = start.AddMilliseconds(offset * 500);
        if (qualityRun)
        {
            CandidateQualityEvidence submittedQuality = CandidateEvidenceServiceTests.Quality(identity);
            submittedQuality.RecordedUtc = submittedUtc;
            Assert.Equal(expected, Store.TryAddQuality(submittedQuality));
            Assert.Equal(expected, Store.Load().Quality.Any(item => item.InvocationId == submittedQuality.InvocationId));
        }
        else
        {
            CandidatePerformanceEvidence submittedPerformance = CandidateEvidenceServiceTests.Performance(Identity());
            submittedPerformance.RecordedUtc = submittedUtc;
            submittedPerformance.Identity.LocalSha256 = new string('b', 64);
            int callbacks = 0;
            Assert.Equal(expected, Store.TryAddPerformance(submittedPerformance, () => { callbacks++; return true; }));
            Assert.Equal(expected ? 1 : 0, callbacks);
            Assert.Equal(expected, Store.Load().Performance.Any(item => item.Identity.LocalSha256 == submittedPerformance.Identity.LocalSha256));
        }
        if (!expected) Assert.Equal(before, File.ReadAllBytes(PathToLedger));
    }

    [Fact]
    public void DuplicateOrMissingCasesAndUnknownMetricFingerprintAreRejected()
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence quality = CandidateEvidenceServiceTests.Quality(identity);
        quality.Cases[1].CaseId = quality.Cases[0].CaseId;
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(quality));
        CandidatePerformanceEvidence performance = CandidateEvidenceServiceTests.Performance(identity);
        performance.Environment.RuntimeFingerprint = "unknown";
        Assert.Throws<InvalidDataException>(() => Store.AddPerformance(performance));
        Assert.False(File.Exists(PathToLedger));
    }

    [Fact]
    public void QualityInvocationIdsAreRequiredUniqueAndProfileScopeIsExact()
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence first = CandidateEvidenceServiceTests.Quality(identity);
        CandidateQualityEvidence second = CandidateEvidenceServiceTests.Quality(identity);
        second.InvocationId = first.InvocationId;
        Store.AddQuality(first);
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(second));

        second = CandidateEvidenceServiceTests.Quality(identity);
        second.QualityProfileSha256 = new string('b', 64);
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(second));

        second = CandidateEvidenceServiceTests.Quality(identity);
        second.InvocationId = string.Empty;
        Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(second));
    }

    [Fact]
    public void RegisteredProfileExactlyMatchesTheCurrentChatSuiteAndPerformanceWorkload()
    {
        CandidateEvaluationProfileDefinition profile = CandidateEvaluationProfileCatalog.ChatInstructionFollowingSmoke;

        Assert.Equal(CandidateTextQualitySuite.Capability, profile.Capability);
        Assert.Equal(CandidateTextQualitySuite.Id, profile.QualitySuiteId);
        Assert.Equal(CandidateTextQualitySuite.Version, profile.QualitySuiteVersion);
        Assert.Equal(CandidateTextQualitySuite.Sha256, profile.QualitySuiteSha256);
        Assert.Equal(CandidateTextQualitySuite.ProfileId, profile.QualityProfileId);
        Assert.Equal(CandidateTextQualitySuite.ProfileVersion, profile.QualityProfileVersion);
        Assert.Equal(CandidateTextQualitySuite.ProfileSha256, profile.QualityProfileSha256);
        Assert.Equal(CandidateTextQualitySuite.WorkloadFingerprint, profile.QualityWorkloadFingerprint);
        Assert.Equal(CandidateTextQualitySuite.Cases.Count, profile.QualityExpectedCaseCount);
        Assert.Equal(CandidateTextQualitySuite.Cases, profile.QualityCases);
        Assert.Equal(CandidateTextPerformanceWorkload.Id, profile.PerformanceWorkloadId);
        Assert.Equal(CandidateTextPerformanceWorkload.Version, profile.PerformanceWorkloadVersion);
        Assert.Equal(CandidateTextPerformanceWorkload.Sha256, profile.PerformanceWorkloadSha256);
        Assert.Equal(CandidateTextPerformanceWorkload.WorkloadFingerprint, profile.PerformanceWorkloadFingerprint);
        Assert.Equal(CandidateTextPerformanceWorkload.Repetitions, profile.PerformanceExpectedRepetitions);
        Assert.Equal(CandidateTextPerformanceWorkload.MaxTokens, profile.MaximumPerformanceGeneratedTokens);
    }

    [Fact]
    public void UnknownOrMixedCurrentScopesAreRejectedByAddAndLoad()
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence quality = CandidateEvidenceServiceTests.Quality(identity);
        quality.Capability = "chat.other";
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(quality));
        Assert.False(File.Exists(PathToLedger));

        var malformedScope = new CandidateEvidenceLedger
        {
            Quality = [quality],
            Performance = [CandidateEvidenceServiceTests.Performance(identity)]
        };
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PathToLedger, JsonSerializer.Serialize(malformedScope,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Throws<InvalidDataException>(() => Store.Load());
    }

    [Theory]
    [InlineData("quality-capability")]
    [InlineData("quality-suite-id")]
    [InlineData("quality-suite-version")]
    [InlineData("quality-suite-hash")]
    [InlineData("quality-profile-id")]
    [InlineData("quality-profile-version")]
    [InlineData("quality-profile-hash")]
    [InlineData("quality-workload-fingerprint")]
    [InlineData("quality-count")]
    [InlineData("quality-order")]
    [InlineData("quality-critical")]
    [InlineData("performance-capability")]
    [InlineData("performance-workload-id")]
    [InlineData("performance-workload-version")]
    [InlineData("performance-workload-hash")]
    [InlineData("performance-repetitions")]
    [InlineData("performance-prompt-tokens")]
    [InlineData("performance-generated-tokens")]
    [InlineData("performance-ttft-aggregate")]
    [InlineData("performance-ttft-after-completion")]
    [InlineData("performance-fingerprint")]
    public void CurrentEvidenceRequiresExactProfileCasesAndPerformanceBounds(string defect)
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence quality = CandidateEvidenceServiceTests.Quality(identity);
        CandidatePerformanceEvidence performance = CandidateEvidenceServiceTests.Performance(identity);
        switch (defect)
        {
            case "quality-capability": quality.Capability = "chat.other"; break;
            case "quality-suite-id": quality.SuiteId = "parux.other.suite"; break;
            case "quality-suite-version": quality.SuiteVersion++; break;
            case "quality-suite-hash": quality.SuiteSha256 = new string('b', 64); break;
            case "quality-profile-id": quality.QualityProfileId = "parux.other.profile"; break;
            case "quality-profile-version": quality.QualityProfileVersion++; break;
            case "quality-profile-hash": quality.QualityProfileSha256 = new string('b', 64); break;
            case "quality-workload-fingerprint": quality.Environment!.WorkloadFingerprint = "quality-workload-sha256:wrong"; break;
            case "quality-count": quality.ExpectedCaseCount++; break;
            case "quality-order": (quality.Cases[0], quality.Cases[1]) = (quality.Cases[1], quality.Cases[0]); break;
            case "quality-critical": quality.Cases[0].Critical = !quality.Cases[0].Critical; break;
            case "performance-capability": performance.Capability = "chat.other"; break;
            case "performance-workload-id": performance.WorkloadId = "parux.other.workload"; break;
            case "performance-workload-version": performance.WorkloadVersion++; break;
            case "performance-workload-hash": performance.WorkloadSha256 = new string('b', 64); break;
            case "performance-repetitions": performance.ExpectedRepetitions++; break;
            case "performance-prompt-tokens": performance.Samples[0].PromptTokens = 2049; break;
            case "performance-generated-tokens":
                performance.Samples[0].GeneratedTokens = CandidateTextPerformanceWorkload.MaxTokens + 1;
                performance.TokenCount++;
                performance.Completed = false;
                performance.ExecutionStatus = "Failed";
                break;
            case "performance-fingerprint": performance.Environment.WorkloadFingerprint = "quality-workload-sha256:wrong"; break;
            case "performance-ttft-aggregate": performance.Samples[0].TimeToFirstTokenMilliseconds++; break;
            case "performance-ttft-after-completion": performance.Samples[0].TimeToFirstTokenMilliseconds = 451; break;
        }

        if (defect.StartsWith("quality", StringComparison.Ordinal))
            Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(quality));
        else
            Assert.Throws<InvalidDataException>(() => CandidateEvidenceStore.Validate(performance));
    }

    [Fact]
    public void LegacyQualityEvidenceRemainsReadableWithoutFabricatedInvocationOrProfile()
    {
        CandidateQualityEvidence legacy = CandidateEvidenceServiceTests.Quality(Identity());
        legacy.RecordVersion = 2;
        legacy.InvocationId = string.Empty;
        legacy.QualityProfileId = string.Empty;
        legacy.QualityProfileVersion = 0;
        legacy.QualityProfileSha256 = string.Empty;

        Store.AddQuality(legacy);

        CandidateQualityEvidence loaded = Assert.Single(Store.Load().Quality);
        Assert.Equal(2, loaded.RecordVersion);
        Assert.Empty(loaded.InvocationId);
        Assert.Empty(loaded.QualityProfileId);

        CandidateQualityEvidence retiredScope = CandidateEvidenceServiceTests.Quality(Identity());
        retiredScope.RecordVersion = 1;
        retiredScope.Capability = "chat.retired.scope";
        retiredScope.SuiteId = "parux.retired.suite";
        Store.AddQuality(retiredScope);
        Assert.Contains(Store.Load().Quality, item => item.Capability == "chat.retired.scope");
    }

    [Fact]
    public void General_chat_v1_history_survives_mixed_restart_but_cannot_resolve_as_current_evidence()
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence historical = CandidateEvidenceServiceTests.GeneralChatQuality(identity,
            historicalV1: true);
        CandidateQualityEvidence current = CandidateEvidenceServiceTests.GeneralChatQuality(identity);
        CandidateQualityEvidence unrelatedSmoke = CandidateEvidenceServiceTests.Quality(identity);
        CandidatePerformanceEvidence unrelatedPerformance = CandidateEvidenceServiceTests.Performance(identity);

        Store.AddQuality(historical);
        Store.AddQuality(current);
        Store.AddQuality(unrelatedSmoke);
        Store.AddPerformance(unrelatedPerformance);
        CandidateEvidenceLedger reopened = new CandidateEvidenceStore(_directory).Load();

        Assert.Equal(3, reopened.Quality.Count);
        Assert.Single(reopened.Performance);
        CandidateQualityEvidence loadedHistorical = Assert.Single(reopened.Quality,
            item => item.SuiteVersion == 1
                && item.Capability == CandidateGeneralChatQualitySuite.Capability);
        CandidateQualityEvidence loadedCurrent = Assert.Single(reopened.Quality,
            item => item.SuiteVersion == CandidateGeneralChatQualitySuite.Version
                && item.Capability == CandidateGeneralChatQualitySuite.Capability);
        CandidateQualityEvidence loadedSmoke = Assert.Single(reopened.Quality,
            item => item.Capability == CandidateTextQualitySuite.Capability);
        string historicalWorkload = "quality-workload-sha256:" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                loadedHistorical.SuiteSha256 + "\n" + "temperature=0|seed=29|max-tokens=96|stream=false")))
            .ToLowerInvariant();
        Assert.Equal(historicalWorkload, loadedHistorical.Environment!.WorkloadFingerprint);
        Assert.False(CandidateEvaluationProfileCatalog.TryResolveQualityEvidence(loadedHistorical, out _));
        Assert.True(CandidateEvaluationProfileCatalog.TryResolveQualityEvidence(loadedCurrent, out _));
        Assert.True(CandidateEvaluationProfileCatalog.TryResolveQualityEvidence(loadedSmoke, out _));

        loadedHistorical.SuiteSha256 = new string('a', 64);
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(loadedHistorical));
    }

    [Fact]
    public void General_chat_v3_rounded_numeric_records_remain_historical_without_disabling_current_evidence()
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence old = CandidateEvidenceServiceTests.GeneralChatQuality(identity);
        string currentWorkload = old.Environment!.WorkloadFingerprint;
        old.SuiteVersion = 3;
        old.SuiteSha256 = "e10658c152e6cdbd0e2cb13f9740ad59743ec21cce733f6067815a047271855f";
        old.Environment.WorkloadFingerprint = "quality-workload-sha256:6fb2bf78966694aa22bc32328928a3461343cf4747e77fd3e95fc9f062fcdcee";
        Store.AddQuality(old);
        Store.AddQuality(CandidateEvidenceServiceTests.GeneralChatQuality(identity));
        CandidateEvidenceLedger reopened = new CandidateEvidenceStore(_directory).Load();

        CandidateQualityEvidence historical = Assert.Single(reopened.Quality, item => item.SuiteVersion == 3);
        CandidateQualityEvidence current = Assert.Single(reopened.Quality, item => item.SuiteVersion == 4);
        Assert.False(CandidateEvaluationProfileCatalog.TryResolveQualityEvidence(historical, out _));
        Assert.False(CandidateEvaluationProfileCatalog.TryResolveQualityWorkload(historical.Environment!.WorkloadFingerprint, out _));
        Assert.True(CandidateEvaluationProfileCatalog.TryResolveQualityEvidence(current, out _));
        historical.Environment.WorkloadFingerprint = currentWorkload;
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(historical));
    }

    [Fact]
    public void Retained_fixed_request_v2_general_chat_and_v2_performance_records_load_but_are_never_current()
    {
        CandidateEvidenceIdentity identity = Identity();
        CandidateQualityEvidence v2 = CandidateEvidenceServiceTests.GeneralChatQuality(identity);
        v2.SuiteVersion = 2;
        v2.SuiteSha256 = "780def6e90be8cd80a17fd857868550a714c7050f5ab1c1c3855c49b3af76c17";
        v2.QualityProfileVersion = 1;
        v2.QualityProfileSha256 = "ce279f61d12fe3729ae722767f78bf2f85b301be9c4f87e9daef079a0b22a13b";
        v2.Environment!.WorkloadFingerprint = "quality-workload-sha256:788f3c14eafb4c99cafa8df239d45f08bc99ee8cc3421bf47e06272863bd8c13";
        CandidatePerformanceEvidence perfV2 = CandidateEvidenceServiceTests.Performance(identity);
        perfV2.WorkloadVersion = 2;
        perfV2.WorkloadSha256 = "fe27546dc5907c249d519d3fc4923b7a5c4eb991be99f594f61822e75e152ef6";
        perfV2.Environment!.WorkloadFingerprint = "performance-workload-sha256:" + perfV2.WorkloadSha256;

        Store.AddQuality(v2);
        Store.AddPerformance(perfV2);
        CandidateEvidenceLedger reopened = new CandidateEvidenceStore(_directory).Load();
        Assert.False(CandidateEvaluationProfileCatalog.TryResolveQualityEvidence(Assert.Single(reopened.Quality), out _));
        Assert.False(CandidateEvaluationProfileCatalog.GeneralChat.MatchesPerformance(Assert.Single(reopened.Performance)));
        Assert.False(CandidateEvaluationProfileCatalog.ChatInstructionFollowingSmoke.MatchesPerformance(reopened.Performance[0]));

        v2.SuiteSha256 = new string('b', 64);
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(v2));
    }
    [Fact]
    public void LegacyV2PerformanceEvidenceRemainsReadableButUsesItsOldMetricSet()
    {
        CandidatePerformanceEvidence legacy = CandidateEvidenceServiceTests.Performance(Identity());
        legacy.RecordVersion = 2;
        legacy.WorkloadVersion = 1;
        legacy.Metrics.RemoveAll(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId);

        Store.AddPerformance(legacy);

        CandidatePerformanceEvidence loaded = Assert.Single(Store.Load().Performance);
        Assert.Equal(2, loaded.RecordVersion);
        Assert.DoesNotContain(loaded.Metrics, metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId);
    }

    private static CandidatePerformanceEvidence LengthRecord(int generated)
    {
        CandidatePerformanceEvidence e = CandidateEvidenceServiceTests.Performance(Identity());
        foreach (CandidatePerformanceSample s in e.Samples) { s.FinishReason = "length"; s.GeneratedTokens = generated; }
        e.TokenCount = generated * 3;
        e.Metrics.Single(m => m.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId).Value =
            1000d * e.TokenCount / e.Samples.Sum(s => s.DecodeMilliseconds);
        return e;
    }

    [Fact]
    public void LengthSamplesAreStoredOnlyAtTheExactTokenBound()
    {
        Store.AddPerformance(LengthRecord(CandidateTextPerformanceWorkload.MaxTokens));
        Assert.Equal("length", Store.Load().Performance.Single().Samples[0].FinishReason);
        Assert.Throws<InvalidDataException>(() => Store.AddPerformance(LengthRecord(95)));
    }

    [Theory]
    [InlineData("Completed", "finish_reason_invalid")]
    [InlineData("Cancelled", "finish_reason_invalid")]
    [InlineData("Failed", "Finish_Reason")]
    [InlineData("Failed", "has space")]
    [InlineData("Failed", "")]
    [InlineData("Failed", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void FailureReasonIsRejectedUnlessBoundedAndOnFailedRecords(string status, string reason)
    {
        CandidatePerformanceEvidence e = CandidateEvidenceServiceTests.Performance(Identity());
        if (status != "Completed")
        {
            e.ExecutionStatus = status; e.Completed = false; e.Cancelled = status == "Cancelled";
            e.Samples.Clear(); e.Repetitions = 0; e.TokenCount = 0; e.Metrics.Clear();
        }
        e.FailureReason = reason;
        Assert.Throws<InvalidDataException>(() => Store.AddPerformance(e));
    }

    [Fact]
    public void FailedRecordWithBoundedReasonRoundTrips()
    {
        CandidatePerformanceEvidence failed = CandidateEvidenceServiceTests.Performance(Identity());
        failed.ExecutionStatus = "Failed"; failed.Completed = false;
        failed.Samples.Clear(); failed.Repetitions = 0; failed.TokenCount = 0; failed.Metrics.Clear();
        failed.FailureReason = "finish_reason_invalid";
        Store.AddPerformance(failed);
        Assert.Equal("finish_reason_invalid", Store.Load().Performance.Single().FailureReason);
    }

    [Fact]
    public void PreChangeRecordKeepsItsExactSerializedShapeAndDigest()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        CandidatePerformanceEvidence record = CandidateEvidenceServiceTests.Performance(Identity());
        string json = System.Text.Json.JsonSerializer.Serialize(record, web);
        string[] keys = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject().Select(p => p.Key).ToArray();
        // Exactly the property set serialized before FailureReason existed.
        Assert.Equal(new[] { "recordVersion", "identity", "capability", "environment", "workloadId",
            "workloadVersion", "workloadSha256", "executionStatus", "expectedRepetitions", "samples",
            "completed", "cancelled", "truncated", "externalFallbackUsed", "repetitions", "tokenCount",
            "metrics", "recordedUtc" }, keys);
        CandidatePerformanceEvidence loaded = System.Text.Json.JsonSerializer.Deserialize<CandidatePerformanceEvidence>(json, web)!;
        Assert.Null(loaded.FailureReason);
        Assert.Equal(CandidateUtilityProofDigest.Performance(record), CandidateUtilityProofDigest.Performance(loaded));
        Store.AddPerformance(record);
        Assert.Equal(CandidateUtilityProofDigest.Performance(record),
            CandidateUtilityProofDigest.Performance(Store.Load().Performance.Single()));
    }

    [Fact]
    public void LegacyV2RecordWithLengthSamplesIsRejected()
    {
        CandidatePerformanceEvidence legacy = LengthRecord(CandidateTextPerformanceWorkload.MaxTokens);
        legacy.RecordVersion = 2; legacy.WorkloadVersion = 1;
        legacy.Metrics.RemoveAll(m => m.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId);
        Assert.Throws<InvalidDataException>(() => Store.AddPerformance(legacy));
    }

    private static CandidateEvidenceIdentity Identity()
    {
        string revision = new('a', 40);
        return new CandidateEvidenceIdentity
        {
            Provider = ModelDiscoveryIdentity.Provider,
            CandidateKey = ModelDiscoveryIdentity.Key("org/model", revision, "weights/model.gguf"),
            RepoId = "org/model", Revision = revision, RepoFilePath = "weights/model.gguf",
            PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl("org/model", revision, "weights/model.gguf"),
            ManagedFileName = "model.gguf", SizeBytes = 9, LocalSha256 = new string('a', 64)
        };
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
