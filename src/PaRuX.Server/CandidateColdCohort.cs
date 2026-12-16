using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum ColdCohortSide { Reference, Challenger }
internal enum ColdCohortPhase { Reserved, Running, Observed, NotRun, Cancelled, Failed, Interrupted, Unavailable, Unverifiable }

/// <summary>Private immutable publisher identity; never stores a local path or request credential.</summary>
internal sealed record ColdCohortFile
{
    internal string CandidateKey { get; }
    internal string ManagedFileName { get; }
    internal CandidateEvaluationReviewedPublisherPin Pin { get; }

    private ColdCohortFile(string candidateKey, string managedFileName, CandidateEvaluationReviewedPublisherPin pin) =>
        (CandidateKey, ManagedFileName, Pin) = (candidateKey, managedFileName, pin);

    internal static ColdCohortFile? Capture(CandidateEvidenceIdentity? identity, CandidateEvaluationReviewedPublisherPin? reviewed) =>
        identity is not null && reviewed?.IsValid() == true && CandidateEvidenceStore.ValidIdentity(identity)
            && ExactTextModelProof.IsEligibleManagedFileName(identity.ManagedFileName)
            && reviewed.Matches(identity.Revision, identity.LocalSha256, identity.SizeBytes)
            ? new(identity.CandidateKey, identity.ManagedFileName, reviewed) : null;

    // Decoding only: the caller must still observe and hash the current file before native use.
    internal static ColdCohortFile? TryRestore(string key, string file, CandidateEvaluationReviewedPublisherPin? pin) =>
        pin?.IsValid() == true && CandidateColdCohort.HasDigest(key)
        && ModelDownloadProvenanceManifestStore.IsSafeFileName(file)
        && ExactTextModelProof.IsEligibleManagedFileName(file) ? new(key, file, pin) : null;

    internal bool Matches(CandidateEvidenceIdentity? identity) => Capture(identity, Pin) == this;
}

internal sealed record ColdCohortLaunch(string Backend, string HardwareFingerprint, string RuntimeFingerprint,
    string BinaryFingerprint, string LaunchFingerprint)
{
    internal bool IsWellFormed => Backend is "text-cuda" or "text-vulkan"
        && RuntimeFingerprint is { Length: > 10 and <= 80 } && RuntimeFingerprint.StartsWith(Backend + ":", StringComparison.Ordinal)
        && RuntimeFingerprint.Length > Backend.Length + 1
        && RuntimeFingerprint[(Backend.Length + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
        && CandidateColdCohort.HasDigest(HardwareFingerprint, "hw2-sha256:")
        && CandidateColdCohort.HasDigest(BinaryFingerprint, "rtv2-sha256:")
        && TextLaunchDescriptor.IsActualLaunchFingerprint(LaunchFingerprint);

    internal bool Matches(CandidateEvaluationEnvironment? environment, string recipeSha256) => environment is not null
        && environment.HardwareFingerprint == HardwareFingerprint && environment.RuntimeFingerprint == RuntimeFingerprint
        && environment.BinaryFingerprint == BinaryFingerprint && environment.ConfigurationFingerprint == LaunchFingerprint
        && environment.WorkloadFingerprint == "performance-workload-sha256:" + recipeSha256;
}

internal sealed record ColdCohortPlan(ColdCohortFile File, ColdCohortLaunch Launch);

/// <summary>Values from one scoped host observation and both exact read-only plans. The capture port must derive
/// continuity from the same live acquisition; a matching digest is not child-opened-byte attestation.</summary>
internal sealed record ColdCohortWitness(DateTime ObservedUtc, string ContinuitySha256,
    ColdCohortPlan Reference, ColdCohortPlan Challenger);

internal sealed record ColdCohortSlot(Guid AttemptId, ColdCohortPhase Phase, DateTime? StartedUtc = null,
    DateTime? TerminalUtc = null, string? ReceiptSha256 = null);

/// <summary>Pure transition source for a future transactional pair owner. Persist the reservation before calling
/// either private job, and use CAS over an unchanged prior envelope on every transition. This type does not
/// execute, publish, or authorize anything and does not attest what bytes a native child actually opened.</summary>
internal sealed class CandidateColdCohort
{
    internal static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(20);
    internal static readonly TimeSpan MaximumWitnessAge = TimeSpan.FromSeconds(30);
    internal Guid CohortId { get; }
    internal DateTime ReservedUtc { get; }
    internal DateTime DeadlineUtc { get; }
    internal string RecipeSha256 { get; }
    internal ColdCohortWitness AdmittedWitness { get; }
    internal ColdCohortSlot Reference { get; }
    internal ColdCohortSlot Challenger { get; }

    private CandidateColdCohort(Guid cohortId, DateTime reservedUtc, DateTime deadlineUtc,
        string recipeSha256, ColdCohortWitness witness, ColdCohortSlot reference, ColdCohortSlot challenger) =>
        (CohortId, ReservedUtc, DeadlineUtc, RecipeSha256, AdmittedWitness, Reference, Challenger) =
            (cohortId, reservedUtc, deadlineUtc, recipeSha256, witness, reference, challenger);

    internal static CandidateColdCohort? TryReserve(Guid id, Guid referenceAttempt, Guid challengerAttempt,
        DateTime nowUtc, DateTime deadlineUtc, ColdCohortWitness? witness)
    {
        if (id == Guid.Empty || referenceAttempt == Guid.Empty || challengerAttempt == Guid.Empty
            || id == referenceAttempt || id == challengerAttempt || referenceAttempt == challengerAttempt
            || !Utc(nowUtc) || !Utc(deadlineUtc) || deadlineUtc <= nowUtc || deadlineUtc - nowUtc > MaximumDuration
            || witness is null || !Fresh(witness.ObservedUtc, nowUtc)
            || !HasDigest(witness.ContinuitySha256) || !Valid(witness.Reference) || !Valid(witness.Challenger)
            || witness.Reference.File.CandidateKey == witness.Challenger.File.CandidateKey
            || string.Equals(witness.Reference.File.ManagedFileName, witness.Challenger.File.ManagedFileName,
                StringComparison.OrdinalIgnoreCase)
            || witness.Reference.File.Pin.Sha256 == witness.Challenger.File.Pin.Sha256
            || witness.Reference.Launch != witness.Challenger.Launch)
            return null;
        return new(id, nowUtc, deadlineUtc, CandidateColdPerformanceRecipe.V1.Sha256, witness,
            new(referenceAttempt, ColdCohortPhase.Reserved), new(challengerAttempt, ColdCohortPhase.Reserved));
    }

    internal bool IsReserved => Reference.Phase == ColdCohortPhase.Reserved && Challenger.Phase == ColdCohortPhase.Reserved;
    internal bool IsTerminal => Challenger.Phase is not (ColdCohortPhase.Reserved or ColdCohortPhase.Running);

    internal bool SameAdmission(CandidateColdCohort other) => CohortId == other.CohortId && ReservedUtc == other.ReservedUtc
        && DeadlineUtc == other.DeadlineUtc && RecipeSha256 == other.RecipeSha256 && AdmittedWitness == other.AdmittedWitness
        && Reference.AttemptId == other.Reference.AttemptId && Challenger.AttemptId == other.Challenger.AttemptId;

    internal bool SameState(CandidateColdCohort other) => SameAdmission(other)
        && Reference == other.Reference && Challenger == other.Challenger;

    internal bool IsImmediateSuccessorOf(CandidateColdCohort prior)
    {
        if (!SameAdmission(prior) || prior.IsTerminal) return false;
        if (Reference != prior.Reference)
            return Advances(prior.Reference, Reference)
                && (Challenger == prior.Challenger || (prior.Challenger.Phase == ColdCohortPhase.Reserved
                    && IsFailure(Reference.Phase) && Challenger.Phase == ColdCohortPhase.NotRun
                    && Challenger.TerminalUtc == Reference.TerminalUtc));
        return Reference.Phase == ColdCohortPhase.Observed && Advances(prior.Challenger, Challenger);

        static bool Advances(ColdCohortSlot before, ColdCohortSlot after) => before.Phase switch
        {
            ColdCohortPhase.Reserved => after.Phase == ColdCohortPhase.Running || (CanAbandon(after.Phase) && after.StartedUtc is null),
            ColdCohortPhase.Running => (after.Phase == ColdCohortPhase.Observed || IsFailure(after.Phase))
                && after.StartedUtc == before.StartedUtc,
            _ => false
        };
    }

    internal static CandidateColdCohort? TryRestore(Guid id, DateTime reservedUtc, DateTime deadlineUtc,
        string recipeSha256, ColdCohortWitness? witness, ColdCohortSlot? reference, ColdCohortSlot? challenger)
    {
        if (reference is null || challenger is null
            || TryReserve(id, reference.AttemptId, challenger.AttemptId, reservedUtc, deadlineUtc, witness) is not { } initial
            || initial.RecipeSha256 != recipeSha256
            || !ValidSlot(reference) || !ValidSlot(challenger)
            || reference.Phase == ColdCohortPhase.NotRun)
            return null;
        if (reference.Phase is ColdCohortPhase.Reserved or ColdCohortPhase.Running)
        {
            if (challenger.Phase != ColdCohortPhase.Reserved) return null;
        }
        else if (IsFailure(reference.Phase))
        {
            if (challenger.Phase != ColdCohortPhase.NotRun || challenger.TerminalUtc != reference.TerminalUtc) return null;
        }
        else if (challenger.Phase == ColdCohortPhase.NotRun || challenger.StartedUtc < reference.TerminalUtc
            || challenger.TerminalUtc < reference.TerminalUtc)
            return null;
        return new(id, reservedUtc, deadlineUtc, recipeSha256, witness!, reference, challenger);

        bool ValidSlot(ColdCohortSlot slot)
        {
            bool started = slot.StartedUtc is { } start && Utc(start) && start >= reservedUtc && start <= deadlineUtc;
            bool ended = slot.TerminalUtc is { } end && Utc(end) && end >= reservedUtc && (slot.StartedUtc is null || end >= slot.StartedUtc);
            return slot.Phase switch
            {
                ColdCohortPhase.Reserved => slot.StartedUtc is null && slot.TerminalUtc is null && slot.ReceiptSha256 is null,
                ColdCohortPhase.Running => started && slot.TerminalUtc is null && slot.ReceiptSha256 is null,
                ColdCohortPhase.Observed => started && ended && slot.TerminalUtc <= deadlineUtc && HasDigest(slot.ReceiptSha256),
                ColdCohortPhase.NotRun => slot.StartedUtc is null && ended && slot.ReceiptSha256 is null,
                _ => IsFailure(slot.Phase) && ended && slot.ReceiptSha256 is null
                    && (started || (slot.StartedUtc is null && CanAbandon(slot.Phase)))
            };
        }
    }

    private static bool CanAbandon(ColdCohortPhase phase) =>
        phase is ColdCohortPhase.Cancelled or ColdCohortPhase.Interrupted or ColdCohortPhase.Unavailable;
    private static bool IsFailure(ColdCohortPhase phase) => CanAbandon(phase)
        || phase is ColdCohortPhase.Failed or ColdCohortPhase.Unverifiable;

    internal CandidateColdCohort? TryStart(ColdCohortSide side, Guid attemptId, DateTime nowUtc, ColdCohortWitness? witness)
    {
        if (!Current(witness, nowUtc) || nowUtc < ReservedUtc || nowUtc > DeadlineUtc
            || !TryGetSlot(side, out var slot) || slot.AttemptId != attemptId || slot.Phase != ColdCohortPhase.Reserved
            || (side == ColdCohortSide.Reference ? Challenger.Phase != ColdCohortPhase.Reserved
                : Reference.Phase != ColdCohortPhase.Observed || nowUtc < Reference.TerminalUtc
                    || witness!.ObservedUtc < Reference.TerminalUtc))
            return null;
        return Replace(side, slot with { Phase = ColdCohortPhase.Running, StartedUtc = nowUtc });
    }

    // An absent, stale, warm, censored, or mismatched result is terminal and does not grant a
    // new attempt. The owner must re-admit a new cohort, not rebind the existing IDs.
    internal CandidateColdCohort? TryFinish(ColdCohortSide side, Guid attemptId, DateTime nowUtc,
        ColdCohortPhase reported, CandidateColdReceipt? receipt, ColdCohortWitness? witness)
    {
        if (!TryGetSlot(side, out var slot) || slot.AttemptId != attemptId || slot.Phase != ColdCohortPhase.Running
            || !Utc(nowUtc) || nowUtc < slot.StartedUtc
            || reported is not (ColdCohortPhase.Observed or ColdCohortPhase.Cancelled or ColdCohortPhase.Failed
                or ColdCohortPhase.Interrupted or ColdCohortPhase.Unavailable or ColdCohortPhase.Unverifiable))
            return null;
        string? digest = null;
        if (reported == ColdCohortPhase.Observed)
        {
            if (nowUtc <= DeadlineUtc && Current(witness, nowUtc)
                && IsObserved(receipt, slot, Plan(side), nowUtc) && witness!.ObservedUtc >= receipt!.RecordedUtc)
                digest = Digest(receipt!);
            else
                reported = ColdCohortPhase.Unverifiable;
        }
        return Terminal(side, slot, nowUtc, reported, digest);
    }

    /// <summary>Reconcile a reserved-but-never-started or interrupted exact attempt. Unrun peer is retired.</summary>
    internal CandidateColdCohort? TryAbandon(ColdCohortSide side, Guid attemptId, DateTime nowUtc,
        ColdCohortPhase reported)
    {
        if (!TryGetSlot(side, out var slot) || slot.AttemptId != attemptId || !Utc(nowUtc) || nowUtc < ReservedUtc
            || reported is not (ColdCohortPhase.Cancelled or ColdCohortPhase.Interrupted or ColdCohortPhase.Unavailable)
            || slot.Phase is not (ColdCohortPhase.Reserved or ColdCohortPhase.Running)
            || nowUtc < slot.StartedUtc
            || (side == ColdCohortSide.Challenger
                && (Reference.Phase != ColdCohortPhase.Observed || nowUtc < Reference.TerminalUtc)))
            return null;
        return Terminal(side, slot, nowUtc, reported, null);
    }

    /// <summary>Read-only retained diagnostic admission, not a score, native measurement claim, or ranking.
    /// The caller supplies one validated store snapshot and current pair witness; no legacy fallback.</summary>
    internal bool CanInspectRetainedDiagnostics(IReadOnlyList<CandidateColdReceipt> snapshot,
        DateTime nowUtc, ColdCohortWitness? witness)
    {
        if (!Current(witness, nowUtc) || Reference.Phase != ColdCohortPhase.Observed
            || Challenger.Phase != ColdCohortPhase.Observed || nowUtc > DeadlineUtc
            || nowUtc < Challenger.TerminalUtc || witness!.ObservedUtc < Challenger.TerminalUtc
            || !ValidSnapshot(snapshot))
            return false;
        return MatchesRetained(snapshot, Reference, AdmittedWitness.Reference)
            && MatchesRetained(snapshot, Challenger, AdmittedWitness.Challenger);
    }

    internal bool HasRetainedReference(IReadOnlyList<CandidateColdReceipt> snapshot) =>
        Reference.Phase == ColdCohortPhase.Observed && ValidSnapshot(snapshot)
        && MatchesRetained(snapshot, Reference, AdmittedWitness.Reference);

    internal static bool SameReceipt(CandidateColdReceipt? a, CandidateColdReceipt? b) =>
        a is not null && b is not null && a.AttemptId == b.AttemptId && Digest(a) == Digest(b);

    private static bool ValidSnapshot(IReadOnlyList<CandidateColdReceipt> snapshot) =>
        snapshot.Count <= CandidateColdReceiptStore.MaximumReceipts && snapshot.All(row => row is not null)
        && snapshot.Select(row => row.AttemptId).Distinct().Count() == snapshot.Count;

    private bool MatchesRetained(IReadOnlyList<CandidateColdReceipt> snapshot, ColdCohortSlot slot, ColdCohortPlan plan)
    {
        var receipt = snapshot.SingleOrDefault(row => row.AttemptId == slot.AttemptId);
        if (!IsObserved(receipt, slot, plan, slot.TerminalUtc!.Value) || Digest(receipt!) != slot.ReceiptSha256) return false;
        // Do not resurrect an older success over a newer (or time-tied) matching identity,
        // including failure or unknown evidence with no usable launch environment.
        return !snapshot.Any(row => row.AttemptId != slot.AttemptId && plan.File.Matches(row.Identity)
            && (!Utc(row.RecordedUtc) || row.RecordedUtc >= receipt!.RecordedUtc));
    }

    private CandidateColdCohort Terminal(ColdCohortSide side, ColdCohortSlot slot, DateTime now,
        ColdCohortPhase phase, string? digest)
    {
        var next = slot with { Phase = phase, TerminalUtc = now, ReceiptSha256 = digest };
        return phase != ColdCohortPhase.Observed && side == ColdCohortSide.Reference && Challenger.Phase == ColdCohortPhase.Reserved
            ? new(CohortId, ReservedUtc, DeadlineUtc, RecipeSha256, AdmittedWitness, next,
                Challenger with { Phase = ColdCohortPhase.NotRun, TerminalUtc = now })
            : Replace(side, next);
    }

    private CandidateColdCohort Replace(ColdCohortSide side, ColdCohortSlot slot) =>
        new(CohortId, ReservedUtc, DeadlineUtc, RecipeSha256, AdmittedWitness,
            side == ColdCohortSide.Reference ? slot : Reference, side == ColdCohortSide.Challenger ? slot : Challenger);

    private bool TryGetSlot(ColdCohortSide side, out ColdCohortSlot slot)
    {
        slot = side == ColdCohortSide.Reference ? Reference : Challenger;
        return side is ColdCohortSide.Reference or ColdCohortSide.Challenger;
    }

    private ColdCohortPlan Plan(ColdCohortSide side) =>
        side == ColdCohortSide.Reference ? AdmittedWitness.Reference : AdmittedWitness.Challenger;

    private bool Current(ColdCohortWitness? witness, DateTime nowUtc) => witness is not null
        && RecipeSha256 == CandidateColdPerformanceRecipe.V1.Sha256
        && Utc(nowUtc) && Fresh(witness.ObservedUtc, nowUtc) && witness.ObservedUtc >= AdmittedWitness.ObservedUtc
        && witness.ContinuitySha256 == AdmittedWitness.ContinuitySha256
        && witness.Reference == AdmittedWitness.Reference && witness.Challenger == AdmittedWitness.Challenger;

    private bool IsObserved(CandidateColdReceipt? receipt, ColdCohortSlot slot, ColdCohortPlan plan, DateTime byUtc)
    {
        if (receipt is null || receipt.AttemptId != slot.AttemptId || !Utc(receipt.RecordedUtc)
            || receipt.RecordedUtc < slot.StartedUtc || receipt.RecordedUtc > byUtc
            || receipt.Status != "Completed" || receipt.FailureReason is not null
            || receipt.RecipeSha256 != RecipeSha256 || !plan.File.Matches(receipt.Identity)
            || !plan.Launch.Matches(receipt.Environment, RecipeSha256)
            || receipt.Samples is null || receipt.Samples.Count != CandidateTextPerformanceWorkload.Repetitions)
            return false;
        for (int i = 0; i < receipt.Samples.Count; i++)
        {
            var sample = receipt.Samples[i];
            if (sample is null || sample.Repetition != i + 1 || sample.Outcome != "pass" || sample.FinishReason != "stop"
                || sample.CachedPromptTokens != 0 || sample.WholePromptTokens != sample.PromptTokens
                || !CandidateTextPerformanceRunner.Valid(new(sample.PromptTokens, sample.PromptMilliseconds,
                    sample.GeneratedTokens, sample.DecodeMilliseconds, sample.CompletionMilliseconds,
                    sample.TimeToFirstTokenMilliseconds, sample.FinishReason)
                { WholePromptTokens = sample.WholePromptTokens, CachedPromptTokens = sample.CachedPromptTokens }))
                return false;
        }
        return true;
    }

    private static string Digest(CandidateColdReceipt receipt) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { domain = "parux.cold-cohort-receipt.v1", receipt }))).ToLowerInvariant();

    private static bool Valid(ColdCohortPlan? plan) => plan is { File: { Pin: { } pin }, Launch: { } launch }
        && pin.IsValid() && HasDigest(plan.File.CandidateKey)
        && ModelDownloadProvenanceManifestStore.IsSafeFileName(plan.File.ManagedFileName)
        && ExactTextModelProof.IsEligibleManagedFileName(plan.File.ManagedFileName) && launch.IsWellFormed;
    private static bool Fresh(DateTime observation, DateTime now) =>
        Utc(observation) && observation <= now && now - observation <= MaximumWitnessAge;
    private static bool Utc(DateTime value) => value != default && value.Kind == DateTimeKind.Utc;
    internal static bool HasDigest(string? value, string prefix = "") =>
        value is not null && value.Length == prefix.Length + 64 && value.StartsWith(prefix, StringComparison.Ordinal)
        && value.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;
}
