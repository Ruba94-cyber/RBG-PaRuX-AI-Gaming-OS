using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// PERF-003b. AUTO may move a turn from the model that is loaded to a larger one ("escalate"). Unbounded, that sent a long
/// prompt to a 30B coder model (14 GB VRAM, 7.8 s to first token) that the caller never asked for. This policy runs before
/// <see cref="CandidatePoolRanker"/> and only NARROWS the pool, like <see cref="AutoTrivialTurnPolicy"/>, so it can never
/// pick a model the ranker would not. It is pure and is applied to AUTO only: an explicit model choice (manual role, exact
/// or scoped Force/Prefer, per-capability override, Quality/Performance/LowVram modes) never reaches it.
///
/// Rules, in order. An escalation target is an unloaded candidate that needs more memory than the loaded one.
/// 1. Corporate or CPU-only hosts never escalate: a swap there costs a long CPU load and extra RAM for little gain.
/// 2. Do not replace a resident if either file size is unobserved. A larger target with unconfirmed fit,
///    malformed or incomplete memory figures, or need above the budget with headroom is also dropped.
///    The live admission check at load time stays the final authority.
/// 3. A larger target is dropped when its own gain over the loaded model is marginal, unless the
///    user chose the Max intelligence or Custom auto profile (those mean "pay for quality").
/// Every narrowing is reported in a sentence that the router appends to the decision's selection reason.
/// </summary>
public static class AutoEscalationPolicy
{
    /// <summary>The resident's maximum tolerated capability deficit as a share of the exact target's score.</summary>
    public const double MarginalGain = 0.10;

    /// <summary>An escalation target may need at most this share of the memory budget.</summary>
    public const double MemoryHeadroom = 0.90;

    /// <summary>Only AUTO is bounded. Manual, Quality, Performance, LowVram and Smart are the user's own choice of trade-off and are never narrowed here.</summary>
    public static bool AppliesTo(string? mode) => string.Equals(mode, RouteMode.Auto, StringComparison.Ordinal);

    public sealed record Outcome(IReadOnlyList<CandidateEvidenceDto> Pool, CandidateEvidenceDto? Loaded, IReadOnlyList<string> Notes)
    {
        public static Outcome Unchanged(IReadOnlyList<CandidateEvidenceDto> pool) => new(pool, null, Array.Empty<string>());

        /// <summary>The sentence(s) for the decision's selection reason, given the candidate the ranker finally chose; null when nothing was decided.</summary>
        public string? Describe(CandidateEvidenceDto? selected)
        {
            if (Loaded is null) return null;
            var parts = new List<string>(Notes);
            if (selected is not null && !SamePath(selected, Loaded) && IsEscalation(selected, Loaded))
            {
                string gain = Quality(Loaded) > 0
                    ? "capability " + Quality(Loaded).ToString("0.00") + " -> " + Quality(selected).ToString("0.00")
                        + " (+" + ((Quality(selected) / Quality(Loaded) - 1) * 100).ToString("0") + "%)"
                    : "the loaded model's capability is unmeasured";
                string fit = selected.EstimatedNeededMib is { } need && selected.AvailableMib is { } have
                    ? "; needs about " + need.ToString("0") + " MiB of " + have.ToString("0") + " MiB available"
                    : string.Empty;
                parts.Add("Escalated from " + Loaded.FileName + " to " + selected.FileName + ": " + gain + fit + ".");
            }
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }
    }

    /// <param name="constrained">Corporate mode or a host with no capable GPU (CPU-only).</param>
    public static Outcome Apply(
        IReadOnlyList<CandidateEvidenceDto> candidates, string? autoProfile, bool constrained)
    {
        CandidateEvidenceDto? loaded = candidates.FirstOrDefault(c => c.IsCurrentlyLoaded && c.HardwareCompatible != false);
        if (loaded is null || candidates.Count < 2) return Outcome.Unchanged(candidates);

        var notes = new List<string>();
        List<CandidateEvidenceDto> pool = candidates.ToList();
        if (constrained)
        {
            // Unknown file lengths are not evidence that a replacement is smaller.
            // Keep the resident eligible and allow positively known same-size or
            // smaller replacements without widening the constrained host budget.
            bool observedSizeMissing = pool.Any(c => !SamePath(c, loaded) && (c.SizeBytes <= 0 || loaded.SizeBytes <= 0));
            int removed = pool.RemoveAll(c => !SamePath(c, loaded)
                && (c.SizeBytes <= 0 || loaded.SizeBytes <= 0 || IsEscalation(c, loaded)));
            if (removed == 0) return new Outcome(candidates, loaded, notes);
            notes.Add(observedSizeMissing
                ? "Kept " + loaded.FileName + " eligible: Corporate or CPU-only hosts skip replacements without confirmed non-larger file sizes."
                : "Kept " + loaded.FileName + " eligible: Corporate or CPU-only hosts do not escalate to a larger model.");
            return new Outcome(pool, loaded, notes);
        }

        if (pool.RemoveAll(c => !SamePath(c, loaded) && (c.SizeBytes <= 0 || loaded.SizeBytes <= 0)) > 0)
            notes.Add("Kept " + loaded.FileName + " eligible: cannot compare unobserved model file sizes.");

        List<CandidateEvidenceDto> targets = pool.Where(c => !SamePath(c, loaded) && IsEscalation(c, loaded)).ToList();
        if (targets.Count == 0) return new Outcome(pool, loaded, notes);

        foreach (CandidateEvidenceDto target in targets)
        {
            double? needed = target.EstimatedNeededMib;
            double? available = target.AvailableMib;
            if (target.HardwareCompatible != true || needed.HasValue != available.HasValue
                || (needed is { } n && (!double.IsFinite(n) || n <= 0))
                || (available is { } a && (!double.IsFinite(a) || a < 0)))
            {
                pool.Remove(target);
                notes.Add("Skipped " + target.FileName + ": larger-model memory fit is unconfirmed or invalid.");
                continue;
            }

            // Keep the existing confirmed-fit-only path if the estimate provider omits
            // both figures; the live loader still checks the exact launch.
            if (needed is { } need && available is { } have && need > have * MemoryHeadroom)
            {
                pool.Remove(target);
                notes.Add("Skipped " + target.FileName + ": needs about " + need.ToString("0") + " MiB, only "
                    + (have * MemoryHeadroom).ToString("0") + " MiB of " + have.ToString("0") + " MiB is usable.");
            }
        }

        bool paidForQuality = AutoIntelligenceProfile.Normalize(autoProfile)
            is AutoIntelligenceProfile.MaxIntelligence or AutoIntelligenceProfile.Custom;
        double loadedQuality = Quality(loaded);
        // Decide separately for each larger model. A smaller or more capable
        // neighbor in the cohort is not evidence that this swap merits its cost.
        if (!paidForQuality && double.IsFinite(loadedQuality) && loadedQuality > 0)
        {
            foreach (CandidateEvidenceDto target in targets)
            {
                double targetQuality = Quality(target);
                if (!double.IsFinite(targetQuality) || targetQuality <= 0)
                {
                    if (pool.Remove(target))
                        notes.Add("Skipped " + target.FileName + ": its capability gain over " + loaded.FileName
                            + " cannot be established from its capability evidence.");
                    continue;
                }
                if (loadedQuality >= targetQuality * (1 - MarginalGain) && pool.Remove(target))
                    notes.Add("Skipped " + target.FileName + ": its capability gain over " + loaded.FileName
                        + " is marginal; a larger swap costs load time and memory.");
            }
        }
        return new Outcome(pool, loaded, notes);
    }

    private static bool IsEscalation(CandidateEvidenceDto candidate, CandidateEvidenceDto loaded) =>
        candidate.SizeBytes > loaded.SizeBytes;

    private static double Quality(CandidateEvidenceDto c) => c.IntelligenceScore ?? c.CapabilityScore ?? 0;

    private static bool SamePath(CandidateEvidenceDto a, CandidateEvidenceDto b) =>
        string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase);
}
