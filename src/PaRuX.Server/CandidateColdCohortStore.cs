using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaRuX.Server;

internal enum ColdCohortWriteOutcome { Applied, Conflict, Capacity, RecoveryRequired }

/// <summary>Private single-owner journal for paired acquisitions only. Hold the lease for the lifetime of the
/// owner, acquire it before startup recovery, and never enter runtime/job/receipt gates from this store.
/// Locks protect cooperating owners; they do not substitute for protecting the configured state directory.</summary>
internal sealed class CandidateColdCohortStore : IDisposable
{
    internal const string FileName = "candidate-cold-cohorts.v1.json";
    internal const string OwnerFileName = "candidate-cold-cohorts.owner";
    internal const int MaximumCohorts = 16;
    private const int MaximumBytes = 128 * 1024;
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _path;
    private readonly FileStream _owner;
    private bool _disposed;
    private bool _recovered;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16
    };

    internal CandidateColdCohortStore(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _directory = Path.GetFullPath(stateDirectory);
        EnsureDirectoryPath();
        Directory.CreateDirectory(_directory);
        EnsureDirectoryPath();
        string ownerPath = Path.Combine(_directory, OwnerFileName);
        EnsureOrdinaryFileIfPresent(ownerPath);
        _owner = new FileStream(ownerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (_owner.Length != 0) throw new InvalidDataException("Cold cohort owner file is not an empty lease.");
        }
        catch
        {
            _owner.Dispose();
            throw;
        }
        _path = Path.Combine(_directory, FileName);
    }

    internal IReadOnlyList<CandidateColdCohort> Read()
    {
        lock (_gate) return ReadCore();
    }

    internal ColdCohortWriteOutcome TryReserve(CandidateColdCohort reservation)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_recovered) return ColdCohortWriteOutcome.RecoveryRequired;
            var current = ReadCore();
            if (!reservation.IsReserved || current.Any(item => !item.IsTerminal)) return ColdCohortWriteOutcome.Conflict;
            var reservedIds = new[] { reservation.CohortId, reservation.Reference.AttemptId, reservation.Challenger.AttemptId };
            if (current.Any(item => reservedIds.Contains(item.CohortId) || reservedIds.Contains(item.Reference.AttemptId)
                || reservedIds.Contains(item.Challenger.AttemptId))) return ColdCohortWriteOutcome.Conflict;
            // No silent eviction or ID reuse. Explicit archive/rotation policy is a separate feature.
            if (current.Count == MaximumCohorts) return ColdCohortWriteOutcome.Capacity;
            current.Add(reservation);
            Save(current);
            return ColdCohortWriteOutcome.Applied;
        }
    }

    internal ColdCohortWriteOutcome TryReplace(CandidateColdCohort expected, CandidateColdCohort replacement)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_recovered) return ColdCohortWriteOutcome.RecoveryRequired;
            var current = ReadCore();
            int index = current.FindIndex(item => item.CohortId == expected.CohortId);
            if (index < 0 || !current[index].SameState(expected) || !replacement.IsImmediateSuccessorOf(current[index]))
                return ColdCohortWriteOutcome.Conflict;
            current[index] = replacement;
            Save(current);
            return ColdCohortWriteOutcome.Applied;
        }
    }

    /// <summary>Explicitly called by a newly acquired exclusive owner before opening job admission.
    /// Reads never reconcile or replay work. Receipt history cannot promote interrupted admission.</summary>
    internal int RecoverInterrupted(DateTime nowUtc)
    {
        if (nowUtc.Kind != DateTimeKind.Utc || nowUtc == default)
            throw new ArgumentException("An exact UTC recovery time is required.", nameof(nowUtc));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recovered) throw new InvalidOperationException("Cold cohort recovery is only available at owner startup.");
            var current = ReadCore();
            int index = current.FindIndex(item => !item.IsTerminal);
            if (index < 0)
            {
                _recovered = true;
                return 0;
            }
            var cohort = current[index];
            bool reference = cohort.Reference.Phase is ColdCohortPhase.Reserved or ColdCohortPhase.Running;
            var abandoned = cohort.TryAbandon(reference ? ColdCohortSide.Reference : ColdCohortSide.Challenger,
                reference ? cohort.Reference.AttemptId : cohort.Challenger.AttemptId, nowUtc, ColdCohortPhase.Interrupted);
            if (abandoned is null)
                // A rolled-back clock cannot establish when a recorded attempt was interrupted.
                throw new InvalidDataException("Cold cohort recovery time predates its admission or running attempt.");
            current[index] = abandoned;
            Save(current);
            _recovered = true;
            return 1;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _owner.Dispose();
        }
    }

    private List<CandidateColdCohort> ReadCore()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureDirectoryPath();
        try
        {
            EnsureOrdinaryFileIfPresent(_path);
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Invalid cold cohort document size.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Cold cohort document changed while reading.");
            var document = JsonSerializer.Deserialize<Document>(bytes, JsonOptions);
            if (document is not { SchemaVersion: 1, Envelopes: { Count: <= MaximumCohorts } })
                throw new InvalidDataException("Invalid cold cohort document.");
            var rows = new List<CandidateColdCohort>(document.Envelopes.Count);
            var ids = new HashSet<Guid>();
            int active = 0;
            foreach (var row in document.Envelopes)
            {
                var cohort = row?.Restore();
                if (cohort is null || !ids.Add(cohort.CohortId) || !ids.Add(cohort.Reference.AttemptId)
                    || !ids.Add(cohort.Challenger.AttemptId) || (!cohort.IsTerminal && ++active > 1))
                    throw new InvalidDataException("Invalid or reused cold cohort identity.");
                rows.Add(cohort);
            }
            return rows;
        }
        catch (FileNotFoundException) { return []; }
        catch (Exception ex) when (ex is EndOfStreamException or JsonException)
        {
            throw new InvalidDataException("Malformed cold cohort document.", ex);
        }
    }

    private void Save(List<CandidateColdCohort> cohorts)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, cohorts.Select(Envelope.From).ToList()), JsonOptions);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Cold cohort document exceeds capacity.");
        EnsureDirectoryPath();
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool ownedTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownedTemporary = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            EnsureDirectoryPath();
            EnsureOrdinaryFileIfPresent(_path);
            File.Move(temporary, _path, overwrite: true);
            ownedTemporary = false;
        }
        finally
        {
            if (ownedTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void EnsureDirectoryPath()
    {
        for (DirectoryInfo? item = new(_directory); item is not null; item = item.Parent)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(item.FullName); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.Directory) == 0
                || (attributes & PaRuX.Contracts.CorporatePackagePathObservation.UnavailableLocalPath) != 0)
                throw new InvalidDataException("Cold cohort directory is not ordinary local storage.");
        }
    }

    private static void EnsureOrdinaryFileIfPresent(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory
                | PaRuX.Contracts.CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                throw new InvalidDataException("Cold cohort file is not ordinary local storage.");
        }
        catch (FileNotFoundException) { }
    }

    private sealed record Document(int SchemaVersion, List<Envelope> Envelopes);

    private sealed record Envelope(Guid CohortId, DateTime ReservedUtc, DateTime DeadlineUtc, string RecipeSha256,
        DateTime WitnessUtc, string ContinuitySha256, Plan ReferencePlan, Plan ChallengerPlan, Slot Reference, Slot Challenger)
    {
        internal static Envelope From(CandidateColdCohort value) => new(value.CohortId, value.ReservedUtc,
            value.DeadlineUtc, value.RecipeSha256, value.AdmittedWitness.ObservedUtc, value.AdmittedWitness.ContinuitySha256,
            Plan.From(value.AdmittedWitness.Reference), Plan.From(value.AdmittedWitness.Challenger),
            Slot.From(value.Reference), Slot.From(value.Challenger));

        internal CandidateColdCohort? Restore() => ReferencePlan?.Restore() is { } reference
            && ChallengerPlan?.Restore() is { } challenger
            ? CandidateColdCohort.TryRestore(CohortId, ReservedUtc, DeadlineUtc, RecipeSha256,
                new(WitnessUtc, ContinuitySha256, reference, challenger), Reference?.Restore(), Challenger?.Restore())
            : null;
    }

    private sealed record Plan(string CandidateKey, string ManagedFileName, string Revision, string Sha256, long SizeBytes,
        string Backend, string HardwareFingerprint, string RuntimeFingerprint, string BinaryFingerprint, string LaunchFingerprint)
    {
        internal static Plan From(ColdCohortPlan plan) => new(plan.File.CandidateKey, plan.File.ManagedFileName,
            plan.File.Pin.Revision, plan.File.Pin.Sha256, plan.File.Pin.SizeBytes, plan.Launch.Backend,
            plan.Launch.HardwareFingerprint, plan.Launch.RuntimeFingerprint, plan.Launch.BinaryFingerprint, plan.Launch.LaunchFingerprint);

        internal ColdCohortPlan? Restore() =>
            ColdCohortFile.TryRestore(CandidateKey, ManagedFileName, new(Revision, Sha256, SizeBytes)) is { } file
                ? new(file, new(Backend, HardwareFingerprint, RuntimeFingerprint, BinaryFingerprint, LaunchFingerprint))
                : null;
    }

    private sealed record Slot(Guid AttemptId, string Phase, DateTime? StartedUtc, DateTime? TerminalUtc, string? ReceiptSha256)
    {
        internal static Slot From(ColdCohortSlot slot) =>
            new(slot.AttemptId, slot.Phase.ToString(), slot.StartedUtc, slot.TerminalUtc, slot.ReceiptSha256);

        internal ColdCohortSlot? Restore() =>
            Enum.TryParse<ColdCohortPhase>(Phase, out var phase) && Enum.GetName(phase) == Phase
                ? new(AttemptId, phase, StartedUtc, TerminalUtc, ReceiptSha256) : null;
    }
}
