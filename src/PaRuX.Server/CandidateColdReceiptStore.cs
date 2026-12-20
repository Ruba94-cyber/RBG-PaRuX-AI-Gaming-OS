using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Private diagnostic recipe; its request flags are not proof of cache state.</summary>
internal sealed class CandidateColdPerformanceRecipe
{
    internal const string Id = "parux.candidate.performance.cold.v1";
    internal const int Version = 1;
    internal static CandidateColdPerformanceRecipe V1 { get; } = new();
    private CandidateColdPerformanceRecipe() { }

    internal string Sha256 { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Id}\n{Version}\n{CandidateTextPerformanceWorkload.Sha256}\ncache_prompt=false\nn_cache_reuse=0"))).ToLowerInvariant();

    internal void Apply(JsonObject payload)
    {
        payload["cache_prompt"] = false;
        payload["n_cache_reuse"] = 0;
    }

    internal CandidateEvaluationEnvironment BindEnvironment(CandidateEvaluationEnvironment current) => new()
    {
        HardwareFingerprint = current.HardwareFingerprint,
        RuntimeFingerprint = current.RuntimeFingerprint,
        BinaryFingerprint = current.BinaryFingerprint,
        ConfigurationFingerprint = current.ConfigurationFingerprint,
        WorkloadFingerprint = "performance-workload-sha256:" + Sha256
    };
}

/// <summary>Orders STOP and the final atomic publication for this one admitted diagnostic attempt.
/// No caller may take a job lifecycle lock from inside the callbacks.</summary>
internal sealed class CandidateColdPublicationGate
{
    private readonly object _gate = new();
    private bool _stopRequested;
    private bool _published;
    internal bool StopRequested => Volatile.Read(ref _stopRequested);

    internal void RequestStop()
    {
        lock (_gate) Volatile.Write(ref _stopRequested, true);
    }

    internal bool TryPublish(Func<bool> finalFence, Action move)
    {
        lock (_gate)
        {
            if (_published || StopRequested || !finalFence() || StopRequested) return false;
            move();
            _published = true;
            return true;
        }
    }
}

internal sealed record CandidateColdRunResult(string Status, bool Committed, CandidateColdReceipt? Receipt);
internal sealed record CandidateColdReceipt(Guid AttemptId, DateTime RecordedUtc, string RecipeSha256,
    CandidateEvidenceIdentity Identity, CandidateEvaluationEnvironment? Environment, string Status, string? FailureReason,
    IReadOnlyList<CandidatePerformanceSample> Samples)
{
    internal string CacheOutcome => Status != "Completed" ? "NotCompleted"
        : Samples.Count != CandidateTextPerformanceWorkload.Repetitions ? "Unknown"
        : Samples.Any(s => s.CachedPromptTokens > 0) ? "ReuseObserved"
        : Samples.All(s => s.CachedPromptTokens == 0 && s.WholePromptTokens == s.PromptTokens) ? "ColdObserved"
        : "Unknown";

    internal static CandidateColdReceipt Create(Guid attemptId, CandidatePerformanceEvidence record,
        CandidateColdPerformanceRecipe recipe) =>
        new(attemptId, DateTime.UtcNow, recipe.Sha256, record.Identity,
            CandidateEvidenceStore.ValidEnvironment(record.Environment) ? record.Environment : null,
            record.ExecutionStatus, record.FailureReason, record.Samples.ToArray());
}

/// <summary>A bounded receipt history, physically separate from any performance/quality or authority ledger.</summary>
internal sealed class CandidateColdReceiptStore
{
    internal const string FileName = "candidate-cold-diagnostic-receipts.json";
    internal const int MaximumReceipts = 32;
    private const int MaximumDocumentBytes = 128 * 1024;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16
    };

    private sealed record Document(
        [property: JsonRequired] int SchemaVersion,
        [property: JsonRequired] long PrunedReceipts,
        [property: JsonRequired] List<CandidateColdReceipt> Receipts);

    private readonly string _path;
    internal CandidateColdReceiptStore(string stateDirectory) => _path = Path.Combine(stateDirectory, FileName);

    internal IReadOnlyList<CandidateColdReceipt> Read()
    {
        lock (Gate) return Load().Receipts;
    }

    internal IReadOnlyList<CandidateColdReceipt>? TryReadRetained()
    {
        if (!Monitor.TryEnter(Gate)) return null;
        try { return Load().Receipts; }
        finally { Monitor.Exit(Gate); }
    }

    internal bool TryAdd(CandidateColdReceipt receipt, Func<bool> finalFence, CandidateColdPublicationGate? publication = null)
    {
        Validate(receipt);
        if (receipt.Status == "Completed" && publication is null)
            throw new InvalidOperationException("Completed cold diagnostics require an attempt publication gate.");
        lock (Gate)
        {
            Document current = Load();
            if (current.Receipts.Any(row => row.AttemptId == receipt.AttemptId)) return false;
            List<CandidateColdReceipt> next = current.Receipts.Prepend(receipt).Take(MaximumReceipts).ToList();
            long pruned = checked(current.PrunedReceipts + (current.Receipts.Count + 1 - next.Count));
            byte[] staged = JsonSerializer.SerializeToUtf8Bytes(new Document(1, pruned, next), JsonOptions);
            if (staged.Length > MaximumDocumentBytes) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsTemporary = false;
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemporary = true;
                    file.Write(staged);
                    file.Flush(flushToDisk: true);
                }
                EnsureOrdinaryIfPresent();
                if (receipt.Status == "Completed")
                    return publication!.TryPublish(finalFence, Move);
                if (!finalFence()) return false;
                Move();
                return true;

                void Move()
                {
                    File.Move(temp, _path, overwrite: true);
                    ownsTemporary = false;
                }
            }
            finally
            {
                if (ownsTemporary)
                {
                    try { File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }

    private Document Load()
    {
        try
        {
            EnsureOrdinaryIfPresent();
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaximumDocumentBytes) throw new InvalidDataException("Invalid cold receipt size.");
            byte[] bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) throw new InvalidDataException("Cold receipt ledger changed while reading.");
            Document? doc = JsonSerializer.Deserialize<Document>(bytes, JsonOptions);
            if (doc is null || doc.SchemaVersion != 1 || doc.PrunedReceipts is < 0 or long.MaxValue
                || doc.Receipts is null || doc.Receipts.Count > MaximumReceipts)
                throw new InvalidDataException("Invalid cold receipt ledger.");
            var ids = new HashSet<Guid>();
            foreach (CandidateColdReceipt receipt in doc.Receipts)
            {
                Validate(receipt);
                if (!ids.Add(receipt.AttemptId)) throw new InvalidDataException("Duplicate cold receipt.");
            }
            return doc;
        }
        catch (FileNotFoundException) { return new Document(1, 0, []); }
        catch (DirectoryNotFoundException) { return new Document(1, 0, []); }
        catch (Exception ex) when (ex is JsonException or EndOfStreamException)
        {
            throw new InvalidDataException("Malformed cold diagnostic receipt ledger.", ex);
        }
    }

    private void EnsureOrdinaryIfPresent()
    {
        try
        {
            if ((File.GetAttributes(_path) & (FileAttributes.Directory
                | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                throw new InvalidDataException("Unsafe cold diagnostic receipt ledger.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static void Validate(CandidateColdReceipt? receipt)
    {
        if (receipt is null || receipt.AttemptId == Guid.Empty || receipt.RecordedUtc.Kind != DateTimeKind.Utc
            || receipt.RecipeSha256 != CandidateColdPerformanceRecipe.V1.Sha256
            || !CandidateEvidenceStore.ValidIdentity(receipt.Identity)
            || receipt.Status is not ("Completed" or "Unavailable" or "Failed" or "Cancelled")
            || receipt.FailureReason is { } reason && (reason.Length is < 1 or > 96
                || reason.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_'))
            || receipt.Samples is null || receipt.Samples.Count > CandidateTextPerformanceWorkload.Repetitions
            || (receipt.Status == "Completed" && receipt.Samples.Count != CandidateTextPerformanceWorkload.Repetitions)
            || (receipt.Environment is null ? receipt.Samples.Count != 0
                : !CandidateEvidenceStore.ValidEnvironment(receipt.Environment)
                    || receipt.Environment.WorkloadFingerprint != "performance-workload-sha256:" + receipt.RecipeSha256))
            throw new InvalidDataException("Invalid cold diagnostic receipt.");
        for (int i = 0; i < receipt.Samples.Count; i++)
        {
            CandidatePerformanceSample sample = receipt.Samples[i];
            if (sample is null || sample.Repetition != i + 1 || sample.Outcome != "pass"
                || !CandidateTextPerformanceRunner.Valid(new TextPerformanceCompletion(sample.PromptTokens,
                    sample.PromptMilliseconds, sample.GeneratedTokens, sample.DecodeMilliseconds,
                    sample.CompletionMilliseconds, sample.TimeToFirstTokenMilliseconds, sample.FinishReason)
                {
                    WholePromptTokens = sample.WholePromptTokens,
                    CachedPromptTokens = sample.CachedPromptTokens
                }))
                throw new InvalidDataException("Invalid cold diagnostic sample.");
        }
    }
}
