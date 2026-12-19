using System.Buffers;
using System.Globalization;
using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Model candidate selection policies. Quality/capability and speed are independent axes.
/// AUTO adds a task-intelligence gate before scoring, so a fast 4B cannot win a difficult request
/// merely because it produces more tokens per second than a materially stronger 27B.
/// </summary>
public static class CandidatePoolRanker
{
    public static CandidateEvidenceDto? Rank(
        IReadOnlyList<CandidateEvidenceDto> candidates,
        string mode,
        string? role = null,
        string? promptText = null,
        string? autoProfile = null,
        AutoRoutingTuningDto? autoTuning = null)
    {
        if (IsAutomaticallyRanked(mode)) candidates = ExcludeIncompatible(candidates);
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];

        return mode switch
        {
            RouteMode.Auto => RankByAuto(candidates, role, promptText, autoProfile, autoTuning),
            RouteMode.Quality => RankByQuality(candidates),
            RouteMode.Performance => RankByPerformance(candidates),
            RouteMode.LowVram => RankByLowVram(candidates),
            RouteMode.Smart => RankBySmart(candidates, role),
            _ => candidates.FirstOrDefault(c => c.IsCurrentAssignment) ?? candidates[0]
        };
    }

    internal static bool IsAutomaticallyRanked(string mode) =>
        mode is RouteMode.Auto or RouteMode.Smart or RouteMode.Quality or RouteMode.Performance or RouteMode.LowVram;

    // Unknown fit is still subject to the live loader gate (and the stricter
    // Corporate policy). A confirmed refusal is never a scoring input.
    internal static IReadOnlyList<CandidateEvidenceDto> ExcludeIncompatible(IReadOnlyList<CandidateEvidenceDto> candidates) =>
        candidates.Any(candidate => candidate.HardwareCompatible == false)
            ? candidates.Where(candidate => candidate.HardwareCompatible != false).ToArray()
            : candidates;

    internal static double? RoutingSpeed(CandidateEvidenceDto candidate) =>
        !candidate.BenchmarkIsHistorical && candidate.BenchmarkTokensPerSecond is { } speed
            && double.IsFinite(speed) && speed > 0 ? speed : null;

    public static CandidateEvidenceDto RankByQuality(IReadOnlyList<CandidateEvidenceDto> candidates) =>
        candidates
            .OrderByDescending(c => c.HardwareCompatible != false)
            .ThenByDescending(c => UsableQuality(c.IntelligenceScore).HasValue)
            .ThenByDescending(c => UsableQuality(c.IntelligenceScore) ?? 0)
            .ThenByDescending(c => UsableQuality(c.CapabilityScore).HasValue)
            .ThenByDescending(c => UsableQuality(c.CapabilityScore) ?? 0)
            .ThenByDescending(c => c.ParameterBillions ?? 0)
            .ThenByDescending(c => RoutingSpeed(c) ?? 0)
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .First();

    public static CandidateEvidenceDto RankByPerformance(IReadOnlyList<CandidateEvidenceDto> candidates)
    {
        IReadOnlyList<CandidateEvidenceDto> eligible = ExcludeIncompatible(candidates);
        if (eligible.Count == 0) eligible = candidates;
        // An older observation of throughput is not a present fit observation.
        // Compare speeds within confirmed fit when available; leave an entirely
        // unknown cohort to normal scoring and the live loader gate.
        var confirmed = eligible.Where(c => c.HardwareCompatible == true).ToArray();
        IReadOnlyList<CandidateEvidenceDto> pool = confirmed.Length > 0 ? confirmed : eligible;
        if (!pool.Any(candidate => RoutingSpeed(candidate).HasValue))
        {
            // Artifact size is an observed footprint, not proof of load time or throughput.
            // A path reported as loaded is not an owned runtime observation.
            return pool
                .OrderByDescending(candidate => candidate.SizeBytes > 0)
                .ThenBy(candidate => candidate.SizeBytes > 0 ? candidate.SizeBytes : 0L)
                .ThenByDescending(candidate => candidate.IntelligenceScore ?? candidate.CapabilityScore ?? 0)
                .ThenBy(candidate => candidate.FileName, StringComparer.OrdinalIgnoreCase)
                .First();
        }

        return pool
            .OrderByDescending(c => RoutingSpeed(c).HasValue)
            .ThenByDescending(c => RoutingSpeed(c) ?? 0)
            .ThenByDescending(c => c.IntelligenceScore ?? c.CapabilityScore ?? 0)
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    public static CandidateEvidenceDto RankByLowVram(IReadOnlyList<CandidateEvidenceDto> candidates)
    {
        // Zero is the live inventory sentinel for an unreadable or empty file.
        // Prefer an actual positive size before comparing sizes or awarding fit.
        List<CandidateEvidenceDto> observed = candidates.Where(c => c.SizeBytes > 0).ToList();
        IReadOnlyList<CandidateEvidenceDto> bySizeEvidence = observed.Count > 0 ? observed : candidates;
        List<CandidateEvidenceDto> compatible = bySizeEvidence.Where(c => c.HardwareCompatible == true).ToList();
        IReadOnlyList<CandidateEvidenceDto> pool = compatible.Count > 0 ? compatible : bySizeEvidence;
        return pool
            .OrderBy(c => c.SizeBytes > 0 ? c.SizeBytes : long.MaxValue)
            .ThenByDescending(c => c.IntelligenceScore ?? 0)
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static double? UsableQuality(double? value) =>
        value is { } score && double.IsFinite(score) && score >= 0 ? score : null;

    private static double ScoringQuality(CandidateEvidenceDto candidate) =>
        UsableQuality(candidate.IntelligenceScore) ?? UsableQuality(candidate.CapabilityScore) ?? 0;

    private sealed record Weights(double Quality, double Performance, double Compatibility, double Loaded)
    {
        public Weights Normalized()
        {
            double total = Quality + Performance + Compatibility + Loaded;
            return total <= 0
                ? new Weights(0.60, 0.20, 0.15, 0.05)
                : new Weights(Quality / total, Performance / total, Compatibility / total, Loaded / total);
        }
    }

    private static Weights WeightsForRole(string? role)
    {
        string normalized = (role ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "coding" or "reasoning" or "planner" or "reviewer" => new Weights(0.62, 0.18, 0.15, 0.05),
            "fast" => new Weights(0.22, 0.55, 0.18, 0.05),
            _ => new Weights(0.52, 0.23, 0.15, 0.10)
        };
    }

    public static CandidateEvidenceDto RankBySmart(
        IReadOnlyList<CandidateEvidenceDto> candidates,
        string? role = null)
    {
        double maxIntelligence = candidates.Max(c => ScoringQuality(c));
        double maxSpeed = candidates.Max(c => RoutingSpeed(c) ?? 0);
        Weights weights = WeightsForRole(role);

        double Score(CandidateEvidenceDto c)
        {
            double qualityRaw = ScoringQuality(c);
            double quality = maxIntelligence > 0 ? qualityRaw / maxIntelligence : 0;
            double performance = maxSpeed > 0 ? (RoutingSpeed(c) ?? 0) / maxSpeed : 0;
            // Unknown still reaches the live loader gate, but only confirmed fit earns this weight.
            double compatibility = c.HardwareCompatible == true ? 1 : 0;
            double loaded = c.IsCurrentlyLoaded ? 1 : 0;
            return quality * weights.Quality
                + performance * weights.Performance
                + compatibility * weights.Compatibility
                + loaded * weights.Loaded;
        }

        return candidates
            .OrderByDescending(Score)
            .ThenByDescending(c => ScoringQuality(c))
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static readonly string[] ComplexTaskSignals =
    [
        "analyz*", "analys*", "analizz*", "ragion*", "reason", "reasoning", "prove", "dimostra",
        "debug*", "implement*", "refactor*", "architecture", "architettur*", "trade-off",
        "compare", "confronta", "step by step", "passo passo", "root cause", "causa radice",
        "research", "ricerca", "comprehensive", "approfond*", "optimiz*", "ottimizz*"
    ];

    private static readonly string[] SimpleTaskSignals =
    [
        "translate", "traduci", "definition", "definizione", "what does", "cosa vuol dire",
        "short answer", "risposta breve", "quick", "quickly", "veloce"
    ];

    // All cues begin at a word boundary. Only intentionally marked stems may continue into a word.
    // Code identifiers and decomposed Unicode letters are word parts, not accidental command cues.
    internal static bool ContainsTaskSignal(string prompt, string signal)
    {
        bool stem = signal.EndsWith('*');
        ReadOnlySpan<char> term = stem ? signal.AsSpan(0, signal.Length - 1) : signal.AsSpan();
        int separator = term.IndexOf(' ');
        ReadOnlySpan<char> firstWord = separator < 0 ? term : term[..separator];
        for (int from = 0; from <= prompt.Length - term.Length;)
        {
            int next = prompt.AsSpan(from).IndexOf(firstWord, StringComparison.OrdinalIgnoreCase);
            if (next < 0) return false;
            int at = from + next;
            int end = at + firstWord.Length;
            bool beginsInWord = Rune.DecodeLastFromUtf16(prompt.AsSpan(0, at), out Rune before, out _) == OperationStatus.Done
                && IsTaskWordPart(before);
            if (beginsInWord || (separator >= 0 && !TryMatchSignalTail(prompt.AsSpan(), term[separator..], ref end)))
            {
                from = at + 1;
                continue;
            }

            bool endsInWord = !stem
                && Rune.DecodeFromUtf16(prompt.AsSpan(end), out Rune after, out _) == OperationStatus.Done
                && IsTaskWordPart(after);
            if (!endsInWord) return true;
            from = at + 1;
        }
        return false;
    }

    // Phrases in user text may wrap across lines or have multiple Unicode spaces.
    // Match them without allocating a normalized prompt or changing its length-based score.
    private static bool TryMatchSignalTail(ReadOnlySpan<char> prompt, ReadOnlySpan<char> tail, ref int end)
    {
        while (!tail.IsEmpty)
        {
            if (end == prompt.Length || !char.IsWhiteSpace(prompt[end])) return false;
            do { end++; } while (end < prompt.Length && char.IsWhiteSpace(prompt[end]));
            tail = tail[1..]; // Skip the single ASCII separator in the configured cue.
            int separator = tail.IndexOf(' ');
            ReadOnlySpan<char> word = separator < 0 ? tail : tail[..separator];
            if (!prompt[end..].StartsWith(word, StringComparison.OrdinalIgnoreCase)) return false;
            end += word.Length;
            tail = separator < 0 ? default : tail[separator..];
        }
        return true;
    }

    private static bool IsTaskWordPart(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    public static double EstimateTaskIntelligenceDemand(string? promptText, string? role = null)
    {
        string normalizedRole = (role ?? string.Empty).Trim().ToLowerInvariant();
        double score = normalizedRole switch
        {
            "reasoning" => 0.78,
            "coding" => 0.74,
            "planner" or "reviewer" or "security" => 0.66,
            "fast" => 0.18,
            _ => 0.38
        };

        string prompt = (promptText ?? string.Empty).Trim();
        if (prompt.Length == 0) return Math.Clamp(score, 0, 1);

        if (prompt.Length > 600) score += 0.08;
        if (prompt.Length > 1_500) score += 0.08;
        if (prompt.Length > 3_500) score += 0.06;
        bool hasCodeFence = prompt.Contains("```", StringComparison.Ordinal);
        if (hasCodeFence) score += 0.08;

        int complexMatches = 0;
        foreach (string signal in ComplexTaskSignals)
            if (ContainsTaskSignal(prompt, signal) && ++complexMatches == 5) break;
        score += complexMatches * 0.04;

        if (prompt.Length < 90) score -= 0.05;
        // A brief answer or translation request is not evidence that a complex task is easy.
        if (complexMatches == 0 && !hasCodeFence)
            foreach (string signal in SimpleTaskSignals)
                if (ContainsTaskSignal(prompt, signal))
                {
                    score -= 0.10;
                    break;
                }

        return Math.Clamp(score, 0.05, 1.0);
    }

    public static CandidateEvidenceDto RankByAuto(
        IReadOnlyList<CandidateEvidenceDto> candidates,
        string? role,
        string? promptText,
        string? autoProfile,
        AutoRoutingTuningDto? autoTuning = null)
    {
        string profile = AutoIntelligenceProfile.Normalize(autoProfile);
        double demand = EstimateTaskIntelligenceDemand(promptText, role);

        List<CandidateEvidenceDto> compatible = candidates.Where(c => c.HardwareCompatible != false).ToList();
        IReadOnlyList<CandidateEvidenceDto> pool = compatible.Count > 0 ? compatible : candidates;
        double maxIntelligence = pool.Max(c => ScoringQuality(c));

        AutoRoutingTuningDto tuning = autoTuning ?? AutoRoutingTuningStore.Defaults();
        double floorRatio = profile switch
        {
            AutoIntelligenceProfile.MaxIntelligence => 0.94,
            AutoIntelligenceProfile.Responsive => 0.54 + (0.18 * demand),
            AutoIntelligenceProfile.Custom => Math.Clamp(
                tuning.MinimumCapabilityRatio + tuning.ComplexityFloorBoost * demand, 0.35, 0.995),
            _ => 0.68 + (0.24 * demand)
        };
        if (maxIntelligence > 0)
        {
            List<CandidateEvidenceDto> capable = pool
                .Where(c => ScoringQuality(c) >= maxIntelligence * floorRatio)
                .ToList();
            if (capable.Count > 0) pool = capable;
        }

        double maxQuality = pool.Max(c => ScoringQuality(c));
        double maxSpeed = pool.Max(c => RoutingSpeed(c) ?? 0);
        Weights weights = profile switch
        {
            AutoIntelligenceProfile.MaxIntelligence => new Weights(0.78, 0.07, 0.12, 0.03),
            AutoIntelligenceProfile.Responsive => new Weights(
                0.35 + 0.15 * demand,
                0.42 - 0.10 * demand,
                0.18,
                0.05),
            AutoIntelligenceProfile.Custom => new Weights(
                tuning.BaseCapabilityWeight + tuning.ComplexityCapabilityBoost * demand,
                Math.Max(0, tuning.BasePerformanceWeight - tuning.ComplexityPerformancePenalty * demand),
                tuning.CompatibilityWeight,
                tuning.LoadedReuseWeight).Normalized(),
            _ => new Weights(
                0.46 + 0.26 * demand,
                0.31 - 0.18 * demand,
                0.16,
                0.07)
        };

        double Score(CandidateEvidenceDto c)
        {
            double qualityRaw = ScoringQuality(c);
            double quality = maxQuality > 0 ? qualityRaw / maxQuality : 0;
            double performance = maxSpeed > 0 ? (RoutingSpeed(c) ?? 0) / maxSpeed : 0;
            // Unknown still reaches the live loader gate, but only confirmed fit earns this weight.
            double compatibility = c.HardwareCompatible == true ? 1 : 0;
            double loaded = c.IsCurrentlyLoaded ? 1 : 0;
            return quality * weights.Quality
                + performance * weights.Performance
                + compatibility * weights.Compatibility
                + loaded * weights.Loaded;
        }

        return pool
            .OrderByDescending(Score)
            .ThenByDescending(c => ScoringQuality(c))
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .First();
    }
}
