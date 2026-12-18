using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Atomic, bounded, local Candidate evidence ledger. Invalid existing data is never replaced.</summary>
internal sealed class CandidateEvidenceStore
{
    internal const string FileName = "candidate-evidence.json";
    internal const int MaximumRecordsPerKind = 128;
    private const int MaximumDocumentBytes = 2 * 1024 * 1024;
    private const int LossMarkerReserveBytes = 128;
    private const int QualityLoss = 1;
    private const int PerformanceLoss = 2;
    private const int BothLosses = QualityLoss | PerformanceLoss;
    private const int MaximumCases = 256;
    private const int MaximumMetrics = 32;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 32
    };
    private static readonly Encoding LedgerEncoding = new UTF8Encoding(false, throwOnInvalidBytes: true);
    // UTF-32 LE must be checked before the shorter UTF-16 LE preamble.
    private static readonly Encoding[] LedgerBomEncodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
        new UTF8Encoding(true, true)
    ];
    private sealed record LedgerSnapshot(byte[] Bytes, string Json, Encoding Encoding);
    private readonly string _path;

    internal CandidateEvidenceStore() : this(ServerState.StateDirectory) { }

    internal CandidateEvidenceStore(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _path = Path.Combine(stateDirectory, FileName);
    }

    /// <summary>Runs a synchronous snapshot/CAS callback under the ledger gate (no writer can interleave).</summary>
    internal static T WithGate<T>(Func<T> body) { lock (Gate) return body(); }

    /// <summary>Read-only advisory snapshots do not wait behind a durable writer.</summary>
    internal static T? TryWithGate<T>(Func<T?> body) where T : class
    {
        if (!Monitor.TryEnter(Gate)) return null;
        try { return body(); }
        finally { Monitor.Exit(Gate); }
    }

    internal CandidateEvidenceLedger Load()
    {
        lock (Gate) return LoadCore();
    }

    internal void AddQuality(CandidateQualityEvidence evidence) => TryAddQuality(evidence);

    internal bool TryAddQuality(CandidateQualityEvidence evidence, Func<bool>? publish = null, Func<bool>? finalFence = null)
    {
        Validate(evidence);
        lock (Gate)
        {
            CandidateEvidenceLedger previous = LoadCore(out LedgerSnapshot? snapshot);
            // Reject replays before retention can discard the earlier row.
            if (evidence.RecordVersion == 3 && previous.Quality.Any(item => item.RecordVersion == 3
                && string.Equals(item.InvocationId, evidence.InvocationId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Candidate quality evidence contains duplicate invocation identities.");
            var quality = previous.Quality.Prepend(evidence).OrderByDescending(item => item.RecordedUtc)
                .Take(MaximumRecordsPerKind).ToList();
            return quality.Any(item => ReferenceEquals(item, evidence))
                && SaveBounded(previous, snapshot, quality, previous.Performance, QualityLoss, publish, finalFence);
        }
    }

    internal void AddPerformance(CandidatePerformanceEvidence evidence) => TryAddPerformance(evidence, null);

    internal bool TryAddPerformance(CandidatePerformanceEvidence evidence, Func<bool>? publish = null, Func<bool>? finalFence = null)
    {
        Validate(evidence);
        lock (Gate)
        {
            CandidateEvidenceLedger previous = LoadCore(out LedgerSnapshot? snapshot);
            var performance = previous.Performance.Prepend(evidence).OrderByDescending(item => item.RecordedUtc)
                .Take(MaximumRecordsPerKind).ToList();
            // The row may already fall outside count retention. Never report
            // that row as committed or replace the ledger in that case.
            return performance.Any(item => ReferenceEquals(item, evidence))
                && SaveBounded(previous, snapshot, previous.Quality, performance, PerformanceLoss, publish, finalFence);
        }
    }

    internal static bool QualityAccountingWasBounded(CandidateEvidenceLedger ledger) => ledger.LoadedNearByteLimit
        || (ledger.RetentionLossMask & QualityLoss) != 0 || ledger.Quality.Count >= MaximumRecordsPerKind;

    internal static bool PerformanceByteAccountingWasBounded(CandidateEvidenceLedger ledger) => ledger.LoadedNearByteLimit
        || (ledger.RetentionLossMask & PerformanceLoss) != 0;

    internal static bool PerformanceAccountingWasBounded(CandidateEvidenceLedger ledger) =>
        PerformanceByteAccountingWasBounded(ledger) || ledger.Performance.Count >= MaximumRecordsPerKind;

    private CandidateEvidenceLedger LoadCore() => LoadCore(out _);

    private CandidateEvidenceLedger LoadCore(out LedgerSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            byte[] bytes;
            using (var file = OpenLedgerIfPresent())
            {
                if (file is null) return new CandidateEvidenceLedger();
                bytes = ReadLedgerBytes(file);
            }
            string json = DecodeLedgerText(bytes, out Encoding encoding);
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonOptions.MaxDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("schemaVersion", out _)
                || !document.RootElement.TryGetProperty("quality", out _)
                || !document.RootElement.TryGetProperty("performance", out _))
                throw new InvalidDataException("The Candidate evidence ledger lacks required fields.");
            RejectAmbiguousProperties(document.RootElement);
            CandidateEvidenceLedger? ledger = document.RootElement.Deserialize<CandidateEvidenceLedger>(JsonOptions);
            Validate(ledger);
            if ((ledger!.SchemaVersion == 1 && document.RootElement.EnumerateObject().Any(property =>
                    string.Equals(property.Name, "retentionLossMask", StringComparison.OrdinalIgnoreCase)))
                || (ledger.SchemaVersion == 2 && (!document.RootElement.TryGetProperty("retentionLossMask", out var marker)
                    || marker.ValueKind != JsonValueKind.Number || !marker.TryGetInt32(out int mask)
                    || mask != ledger.RetentionLossMask)))
                throw new InvalidDataException("Invalid Candidate retention accounting marker.");
            ledger.LoadedNearByteLimit = bytes.Length > MaximumDocumentBytes - LossMarkerReserveBytes;
            snapshot = new LedgerSnapshot(bytes, json, encoding);
            return ledger;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidDataException("The Candidate evidence ledger is malformed.", ex);
        }
    }

    private FileStream? OpenLedgerIfPresent()
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(_path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The Candidate evidence ledger is unsafe.");
        return new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static string ReadLedgerText(Stream file) => DecodeLedgerText(ReadLedgerBytes(file), out _);

    private static byte[] ReadLedgerBytes(Stream file)
    {
        // Bound the bytes read from the opened file, not just an earlier path
        // observation. Refuse a shrinking or growing snapshot without parsing
        // any of it or allocating for unexpected additional bytes.
        long length = file.Length;
        if (length is < 0 or > MaximumDocumentBytes)
            throw new InvalidDataException("The Candidate evidence ledger is oversized.");
        byte[] bytes = new byte[(int)length];
        try
        {
            file.ReadExactly(bytes);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("The Candidate evidence ledger changed while being read.", ex);
        }
        if (file.ReadByte() != -1)
            throw new InvalidDataException("The Candidate evidence ledger changed while being read.");

        return bytes;
    }

    private static string DecodeLedgerText(byte[] bytes, out Encoding encoding)
    {
        // Retain legacy encodings, but reject malformed bytes. Replacement
        // characters would enlarge a later marker-only rewrite beyond the
        // space proven available in the original file.
        encoding = LedgerEncoding;
        foreach (Encoding candidate in LedgerBomEncodings)
        {
            if (!bytes.AsSpan().StartsWith(candidate.Preamble)) continue;
            encoding = candidate;
            break;
        }
        try
        {
            return encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The Candidate evidence ledger contains invalid encoding.", ex);
        }
    }

    private static void RejectAmbiguousProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            // The ledger historically reads property names case-insensitively.
            // A second spelling must not override earlier evidence or disappear
            // when the next writer serializes the ledger.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    throw new InvalidDataException("The Candidate evidence ledger contains ambiguous properties.");
                RejectAmbiguousProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in element.EnumerateArray())
                RejectAmbiguousProperties(child);
        }
    }

    private bool SaveBounded(CandidateEvidenceLedger previous, LedgerSnapshot? snapshot, List<CandidateQualityEvidence> quality,
        List<CandidatePerformanceEvidence> performance, int attemptedKind, Func<bool>? publish, Func<bool>? finalFence)
    {
        int priorLoss = previous.LoadedNearByteLimit ? BothLosses : previous.RetentionLossMask;
        var proposed = new CandidateEvidenceLedger
        {
            SchemaVersion = priorLoss != 0 ? 2 : 1,
            RetentionLossMask = priorLoss,
            Quality = quality,
            Performance = performance
        };
        Validate(proposed);
        string json = JsonSerializer.Serialize(proposed, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) <= MaximumDocumentBytes - LossMarkerReserveBytes)
            return PublishLedger(json, snapshot, publish, finalFence);

        int newLoss = priorLoss | attemptedKind;
        if (previous.RetentionLossMask == newLoss) return false;
        // Rewrite only the root version and marker. Compact or structurally
        // sparse legacy records must not expand because a write was refused.
        Encoding encoding = snapshot?.Encoding ?? LedgerEncoding;
        string marker = MarkHistoryLoss(snapshot?.Json ?? "{\"schemaVersion\":1,\"quality\":[],\"performance\":[]}", newLoss);
        if (encoding.GetByteCount(marker) + encoding.Preamble.Length <= MaximumDocumentBytes)
            PublishLedger(marker, snapshot, publish, finalFence, encoding);
        return false;
    }

    private static string MarkHistoryLoss(string json, int mask)
    {
        byte[] source = Encoding.UTF8.GetBytes(json);
        var tokens = new Utf8JsonReader(source, new JsonReaderOptions { MaxDepth = JsonOptions.MaxDepth });
        var edits = new List<(int Start, int End, byte[] Value)>(2);
        int rootEnd = -1;
        bool existingMask = false, sawVersion = false;
        byte value = (byte)('0' + mask);
        while (tokens.Read())
        {
            if (tokens.TokenType == JsonTokenType.PropertyName && tokens.CurrentDepth == 1)
            {
                bool version = tokens.ValueTextEquals("schemaVersion"u8);
                bool loss = tokens.ValueTextEquals("retentionLossMask"u8);
                if (version || loss)
                {
                    if (!tokens.Read())
                        throw new InvalidDataException("Candidate retention marker lacks a value.");
                    edits.Add(((int)tokens.TokenStartIndex, (int)tokens.BytesConsumed, [version ? (byte)'2' : value]));
                    existingMask |= loss;
                    sawVersion |= version;
                }
            }
            else if (tokens.TokenType == JsonTokenType.EndObject && tokens.CurrentDepth == 0)
                rootEnd = (int)tokens.TokenStartIndex;
        }
        if (rootEnd < 0 || !sawVersion)
            throw new InvalidDataException("Candidate retention marker lacks a version.");
        if (!existingMask)
            edits.Add((rootEnd, rootEnd, [.. ",\"retentionLossMask\":"u8, value]));
        using var updated = new MemoryStream(source.Length + 32);
        int offset = 0;
        foreach (var edit in edits)
        {
            updated.Write(source.AsSpan(offset, edit.Start - offset));
            updated.Write(edit.Value);
            offset = edit.End;
        }
        updated.Write(source.AsSpan(offset));
        return Encoding.UTF8.GetString(updated.GetBuffer(), 0, (int)updated.Length);
    }

    // Match the exact prepared base, including encoding and whitespace. This
    // is a bounded re-observation, not an atomic CAS against outside editors.
    private bool PreparedBaseAllowsPublication(LedgerSnapshot? expected, Func<bool>? finalFence)
    {
        using var file = OpenLedgerIfPresent();
        if (file is null || expected is null)
            return file is null && expected is null && finalFence?.Invoke() != false;
        ReadOnlySpan<byte> original = expected.Bytes;
        if (file.Length != original.Length) return false;
        Span<byte> chunk = stackalloc byte[4096];
        while (!original.IsEmpty)
        {
            int length = Math.Min(original.Length, chunk.Length);
            Span<byte> observed = chunk[..length];
            if (file.ReadAtLeast(observed, length, false) != length
                || !observed.SequenceEqual(original[..length])) return false;
            original = original[length..];
        }
        // Keep the read-sharing handle until the production fence has observed
        // the current model, Gaming and cancellation after the bounded read.
        return file.ReadByte() == -1 && finalFence?.Invoke() != false;
    }

    private bool PublishLedger(string json, LedgerSnapshot? expected, Func<bool>? publish,
        Func<bool>? finalFence, Encoding? encoding = null)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json, encoding ?? LedgerEncoding);
            if (publish?.Invoke() == false || !PreparedBaseAllowsPublication(expected, finalFence)) return false;
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void Validate(CandidateEvidenceLedger? ledger)
    {
        if (ledger is null || (ledger.SchemaVersion, ledger.RetentionLossMask) is not ((1, 0) or (2, QualityLoss or PerformanceLoss or BothLosses))
            || ledger.Quality is null || ledger.Performance is null
            || ledger.Quality.Count > MaximumRecordsPerKind || ledger.Performance.Count > MaximumRecordsPerKind)
            throw new InvalidDataException("The Candidate evidence ledger has invalid or unsupported data.");
        foreach (CandidateQualityEvidence item in ledger.Quality) Validate(item);
        foreach (CandidatePerformanceEvidence item in ledger.Performance) Validate(item);
        string[] qualityInvocationIds = ledger.Quality.Where(item => item.RecordVersion == 3)
            .Select(item => item.InvocationId).ToArray();
        if (qualityInvocationIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != qualityInvocationIds.Length)
            throw new InvalidDataException("Candidate quality evidence contains duplicate invocation identities.");
    }

    internal static void Validate(CandidateQualityEvidence? item)
    {
        if (item is null || item.RecordVersion is not (1 or 2 or 3) || !ValidIdentity(item.Identity)
            || !ValidLabel(item.Capability, 96) || !ValidLabel(item.SuiteId, 128)
            || item.SuiteVersion <= 0 || !ValidSha(item.SuiteSha256)
            || item.ExpectedCaseCount is < 1 or > MaximumCases || item.Cases is null
            || item.Cases.Count > item.ExpectedCaseCount || !ValidUtc(item.RecordedUtc)
            || item.PassCount < 0 || item.FailCount < 0 || item.InconclusiveCount < 0 || item.ErrorCount < 0)
            throw new InvalidDataException("Invalid Candidate quality evidence.");

        // Version 1 predates scoped evidence identities. Keep it structurally readable as history;
        // qualification paths already require record version 3 and an exact current profile.
        CandidateEvaluationProfileDefinition profile = CandidateEvaluationProfileCatalog.ChatInstructionFollowingSmoke;
        if (item.RecordVersion is 2 or 3
            && !CandidateEvaluationProfileCatalog.TryResolveStoredQualityEvidence(item, out profile))
            throw new InvalidDataException("Candidate quality evidence uses an unknown suite scope.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (CandidateQualityCaseResult result in item.Cases)
        {
            if (result is null || !ValidLabel(result.CaseId, 128) || !ids.Add(result.CaseId)
                || result.Outcome is not ("pass" or "fail" or "inconclusive" or "error"))
                throw new InvalidDataException("Invalid Candidate quality case outcome.");
        }
        if (item.RecordVersion is 2 or 3)
        {
            if (!profile.MatchesQualitySuiteIdentity(item) || item.ExpectedCaseCount != profile.QualityExpectedCaseCount
                || item.ExecutionStatus is not ("Completed" or "Failed" or "Cancelled" or "Unavailable")
                || (item.ExecutionStatus == "Completed") != item.Completed
                || item.Cancelled != (item.ExecutionStatus == "Cancelled")
                || item.ExternalFallbackUsed
                || (item.ExecutionStatus != "Unavailable" && !ValidEnvironment(item.Environment))
                || (item.Environment is not null && (!ValidEnvironment(item.Environment)
                    || item.Environment.WorkloadFingerprint != profile.QualityWorkloadFingerprint))
                || item.Cases.Count > profile.QualityExpectedCaseCount)
                throw new InvalidDataException("Invalid v2 Candidate quality evidence.");
            for (int index = 0; index < item.Cases.Count; index++)
            {
                CandidateQualityCaseResult result = item.Cases[index];
                CandidateTextQualitySuite.Case expected = profile.QualityCases[index];
                if (result.CaseId != expected.Id || result.Critical != expected.Critical
                    || (result.FinishReason is not ("stop" or "length" or "missing" or "invalid" or "error")
                        && (!expected.OfferFixtureTool || result.FinishReason != "tool_calls"))
                    || (result.Outcome == "pass" && (result.FinishReason != expected.ExpectedFinishReason || result.Truncated))
                    || (result.FinishReason == "length" && !result.Truncated))
                    throw new InvalidDataException("Invalid v2 Candidate quality case metadata.");
            }
            if (item.Completed && item.Cases.Count != profile.QualityExpectedCaseCount)
                throw new InvalidDataException("Completed Candidate quality run lacks cases.");
        }
        if (item.RecordVersion == 3
            && (!Guid.TryParseExact(item.InvocationId, "N", out Guid invocation) || invocation == Guid.Empty
                || !profile.MatchesQualityProfile(item)
                || !ValidSha(item.QualityProfileSha256)))
            throw new InvalidDataException("Invalid v3 Candidate quality invocation or profile scope.");
        if (item.PassCount != item.Cases.Count(c => c.Outcome == "pass")
            || item.FailCount != item.Cases.Count(c => c.Outcome == "fail")
            || item.InconclusiveCount != item.Cases.Count(c => c.Outcome == "inconclusive")
            || item.ErrorCount != item.Cases.Count(c => c.Outcome == "error"))
            throw new InvalidDataException("Candidate quality case counts disagree.");
    }

    internal static void Validate(CandidatePerformanceEvidence? item)
    {
        CandidateEvaluationProfileDefinition profile = CandidateEvaluationProfileCatalog.ChatInstructionFollowingSmoke;
        if (item is null || item.RecordVersion is not (1 or 2 or 3) || !ValidIdentity(item.Identity)
            || !ValidLabel(item.Capability, 96) || item.Environment is null
            || (item.RecordVersion == 1 && !ValidEnvironment(item.Environment))
            || item.Repetitions is < 0 or > 100000 || item.TokenCount is < 0 or > 1000000000
            || item.Metrics is null || item.Metrics.Count > MaximumMetrics || !ValidUtc(item.RecordedUtc)
            || (item.RecordVersion == 1 && (item.Repetitions < 1 || item.TokenCount < 1 || item.Metrics.Count < 1)))
            throw new InvalidDataException("Invalid Candidate performance evidence.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (CandidateMeasuredMetric metric in item.Metrics)
        {
            if (metric is null || !ValidLabel(metric.Name, 96) || !ValidLabel(metric.Unit, 32)
                || !double.IsFinite(metric.Value) || metric.Value < 0 || !names.Add(metric.Name))
                throw new InvalidDataException("Invalid Candidate measured metric.");
        }
        if (item.RecordVersion is 2 or 3)
        {
            bool currentVersion = item.RecordVersion == 3;
            // Record v3 may carry the retained workload v2 identity (history only, never current).
            if (currentVersion) profile = CandidateEvaluationProfileCatalog.ResolveStoredPerformanceEvidence(item);
            if ((currentVersion && !profile.MatchesPerformance(item))
                || (!currentVersion && (item.WorkloadId != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
                    || item.WorkloadVersion != 1 || item.ExpectedRepetitions != CandidateTextPerformanceWorkload.Repetitions))
                || (item.ExecutionStatus != "Unavailable" && (!ValidEnvironment(item.Environment)
                    || (currentVersion && item.Environment.WorkloadFingerprint != profile.PerformanceWorkloadFingerprint)))
                || (currentVersion && ValidEnvironment(item.Environment)
                    && item.Environment.WorkloadFingerprint != profile.PerformanceWorkloadFingerprint)
                || item.ExecutionStatus is not ("Completed" or "Failed" or "Cancelled" or "Unavailable")
                || item.Completed != (item.ExecutionStatus == "Completed")
                || item.Cancelled != (item.ExecutionStatus == "Cancelled")
                || item.ExternalFallbackUsed
                || (item.FailureReason is not null && (item.ExecutionStatus != "Failed"
                    || item.FailureReason.Length is < 1 or > 48
                    || !item.FailureReason.All(c => c is (>= 'a' and <= 'z') or '_')))
                || item.Samples is null || item.Samples.Count > item.ExpectedRepetitions
                || item.Repetitions != item.Samples.Count
                || item.TokenCount != item.Samples.Sum(s => (long)(s?.GeneratedTokens ?? 0)))
                throw new InvalidDataException("Invalid v2 Candidate performance evidence.");
            for (int index = 0; index < item.Samples.Count; index++)
            {
                CandidatePerformanceSample sample = item.Samples[index];
                if (sample is null || sample.Repetition != index + 1 || sample.Outcome != "pass"
                    || (sample.FinishReason != "stop"
                        && !(currentVersion && sample.FinishReason == "length"
                            && sample.GeneratedTokens == profile.MaximumPerformanceGeneratedTokens))
                    || sample.PromptTokens is <= 0
                    || sample.PromptTokens > profile.MaximumPerformancePromptTokens
                    || !CandidatePerformanceStreamParser.CoherentPromptObservation(
                        sample.PromptTokens, sample.WholePromptTokens, sample.CachedPromptTokens)
                    || sample.GeneratedTokens is <= 0
                    || sample.GeneratedTokens > profile.MaximumPerformanceGeneratedTokens
                    || !Positive(sample.PromptMilliseconds) || !Positive(sample.DecodeMilliseconds)
                    || !Positive(sample.CompletionMilliseconds)
                    || (currentVersion && (!Positive(sample.TimeToFirstTokenMilliseconds)
                        || sample.TimeToFirstTokenMilliseconds > sample.CompletionMilliseconds)))
                    throw new InvalidDataException("Invalid v2 Candidate performance sample.");
            }
            if (item.Completed && (item.Truncated || item.Samples.Count != item.ExpectedRepetitions
                || item.TokenCount <= 0 || item.Metrics.Count != (currentVersion ? profile.PerformanceMetrics.Count : 3)
                || !HasMetric(item, profile.PerformanceMetrics[0].Name, profile.PerformanceMetrics[0].Unit,
                    1000d * item.Samples.Sum(s => s.PromptTokens) / item.Samples.Sum(s => s.PromptMilliseconds))
                || !HasMetric(item, profile.PerformanceMetrics[1].Name, profile.PerformanceMetrics[1].Unit,
                    1000d * item.TokenCount / item.Samples.Sum(s => s.DecodeMilliseconds))
                || !HasMetric(item, profile.PerformanceMetrics[2].Name, profile.PerformanceMetrics[2].Unit,
                    item.Samples.Average(s => s.CompletionMilliseconds))
                || (currentVersion && !HasMetric(item, CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId,
                    CandidatePerformanceMetric.MillisecondsUnit, item.Samples.Average(s => s.TimeToFirstTokenMilliseconds)))))
                throw new InvalidDataException("Incomplete v2 Candidate performance evidence.");
        }
    }

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;

    private static bool HasMetric(CandidatePerformanceEvidence item, string name, string unit, double expected) =>
        Positive(expected) && item.Metrics.Any(m => m.Name == name && m.Unit == unit && Positive(m.Value)
            && Math.Abs(m.Value - expected) <= Math.Max(1e-9, expected * 1e-9));

    internal static bool ValidIdentity(CandidateEvidenceIdentity? identity) => identity is not null
        && identity.Provider == ModelDiscoveryIdentity.Provider
        && ModelDiscoveryIdentity.IsSafeRepoId(identity.RepoId)
        && !string.IsNullOrWhiteSpace(identity.Revision)
        && ModelRevisionIdentity.Normalize(identity.Revision) == identity.Revision
        && ModelDiscoveryIdentity.IsSafeRepoFilePath(identity.RepoFilePath)
        && identity.CandidateKey == ModelDiscoveryIdentity.Key(identity.RepoId, identity.Revision, identity.RepoFilePath)
        && identity.PinnedSourceUrl == ModelDiscoveryIdentity.PinnedUrl(identity.RepoId, identity.Revision, identity.RepoFilePath)
        && ModelDownloadProvenanceManifestStore.IsSafeFileName(identity.ManagedFileName)
        && identity.ManagedFileName == identity.RepoFilePath.Split('/')[^1]
        && identity.SizeBytes >= 0 && ValidSha(identity.LocalSha256);

    internal static bool ValidEnvironment(CandidateEvaluationEnvironment? value) => value is not null
        && ValidFingerprint(value.HardwareFingerprint) && ValidFingerprint(value.RuntimeFingerprint)
        && ValidFingerprint(value.BinaryFingerprint) && ValidFingerprint(value.ConfigurationFingerprint)
        && ValidFingerprint(value.WorkloadFingerprint);

    private static bool ValidFingerprint(string? value) => ValidLabel(value, 256)
        && !string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(value, "unavailable", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(value, "n/a", StringComparison.OrdinalIgnoreCase);

    private static bool ValidLabel(string? value, int max) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= max && value == value.Trim() && value.All(c => !char.IsControl(c));

    private static bool ValidSha(string? value) => value is { Length: 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ValidUtc(DateTime value) => value != default && value.Kind == DateTimeKind.Utc;
}
