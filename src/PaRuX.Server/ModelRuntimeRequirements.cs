using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One data row: a model identity (GGUF architecture and/or repo-id pattern) and the oldest llama.cpp build known to load it.</summary>
/// <param name="Architecture">GGUF architecture name as llama.cpp reports it.</param>
/// <param name="RepoPattern">Matched against the Hugging Face repo id (owner/name), case-insensitive.</param>
/// <param name="MinimumBuild">Numeric part of the llama.cpp build tag (bNNNNN).</param>
/// <param name="Provenance">Where the minimum build comes from, so an unverified value is never presented as fact.</param>
public sealed record ModelRuntimeRequirement(string Architecture, Regex RepoPattern, int MinimumBuild, string Provenance, string DisplayName);

/// <summary>The installed text runtime as far as a suitability check needs it.</summary>
public sealed record InstalledRuntime(string? BuildTag, ComponentOwnership Ownership, string? Directory = null)
{
    internal bool UniqueManagedAdvicePackage { get; init; }
    internal bool AmbiguousAdvicePackage { get; init; }
    // Private inventory witness for a narrow family-listing consensus only.
    // It does not choose a backend or publish local paths in the advice.
    internal IReadOnlyList<string>? UnselectedManagedAdviceExecutables { get; init; }
}

public enum RuntimeRequirementVerdict
{
    /// <summary>No known runtime requirement for this model.</summary>
    NotApplicable,
    Satisfied,
    /// <summary>The runtime is PaRuX-managed, so PaRuX may propose (not silently apply) an update.</summary>
    NeedsRuntimeUpdate,
    /// <summary>The runtime is user-managed or system-detected: tell the user, never modify it.</summary>
    NeedsUserAction,
    /// <summary>Advisory package observations cannot establish runtime compatibility.</summary>
    Unverified
}

public sealed record ModelRuntimeAssessment(
    RuntimeRequirementVerdict Verdict,
    string Message,
    bool CanProposeManagedUpdate,
    int? RequiredBuild = null,
    string? Provenance = null);

/// <summary>
/// Data-driven "this model needs at least this llama.cpp build" table. It exists so a model whose GGUF
/// architecture is newer than the installed runtime is reported as an actionable runtime problem before
/// download/launch instead of failing at load with "unknown model architecture".
/// </summary>
public static class ModelRuntimeRequirements
{
    public static IReadOnlyList<ModelRuntimeRequirement> Table { get; } = new List<ModelRuntimeRequirement>
    {
        new(
            Architecture: "flint",
            RepoPattern: new Regex(@"(^|/)flint(-gguf)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            // Verified: architecture merged into llama.cpp master 2026-10-21 (ggml-org/llama.cpp#30928).
            // The first release build number below comes from a secondary source only.
            MinimumBuild: 11827,
            Provenance: "secondary-source, unverified: first included in llama.cpp build b11827 (architecture merged 2026-10-21 in ggml-org/llama.cpp#30928)",
            DisplayName: "Flint")
    };

    public static ModelRuntimeRequirement? Find(string? repoId, string? architecture)
    {
        foreach (ModelRuntimeRequirement row in Table)
        {
            if (!string.IsNullOrWhiteSpace(architecture)
                && string.Equals(architecture.Trim(), row.Architecture, StringComparison.OrdinalIgnoreCase))
                return row;
            if (!string.IsNullOrWhiteSpace(repoId) && row.RepoPattern.IsMatch(repoId.Trim()))
                return row;
        }
        return null;
    }

    /// <summary>Numeric part of a "bNNNN" llama.cpp tag; null for anything else (never guessed).</summary>
    public static int? TryParseBuild(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        Match m = Regex.Match(tag.Trim(), @"^b(\d{1,9})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : null;
    }

    public static ModelRuntimeAssessment Evaluate(
        string? repoId, string? architecture, string? installedBuildTag, ComponentOwnership ownership,
        string? runtimeDirectory = null)
    {
        // The installed build itself is the best evidence: it lists every architecture it can load, so this works
        // for model families that appear after this table was written.
        RuntimeArchitectureSupport dynamic = LlamaRuntimeArchitectureSupport.Check(runtimeDirectory, architecture);
        return EvaluateObservation(Find(repoId, architecture), architecture, installedBuildTag, ownership, dynamic);
    }

    // Only the default starter recommendation uses this stricter assessment.
    // The string scan is an observation, never negative native loader proof.
    internal static ModelRuntimeAssessment EvaluateForStarter(string? repoId, string? architecture, InstalledRuntime? runtime,
        bool exactDeclaredArchitecture, RuntimeStarterPackageConsensus? starterConsensus = null)
    {
        ModelRuntimeRequirement? requirement = Find(repoId, architecture);
        bool hasExactArchitecture = exactDeclaredArchitecture && LlamaRuntimeArchitectureSupport.IsCanonicalArchitecture(architecture);
        ModelRuntimeAssessment Unverified(string message) => new(RuntimeRequirementVerdict.Unverified, message, false);
        if (runtime is { AmbiguousAdvicePackage: true })
        {
            // The product can legitimately install CUDA and Vulkan together.
            // Do not guess which one the future exact load will choose. Only
            // unanimous package-level family evidence can aid a pinned text offer.
            if (hasExactArchitecture && starterConsensus?.AllList(architecture!) == true)
                return new(RuntimeRequirementVerdict.Satisfied, string.Empty, false, requirement?.MinimumBuild,
                    "all detected managed runtime packages list the reported text architecture; exact load not verified");
            return requirement is null && !hasExactArchitecture ? new(RuntimeRequirementVerdict.NotApplicable, string.Empty, false)
                : Unverified("More than one text runtime was detected. Compatibility for the selected package has not been verified.");
        }

        // Do not scan support DLLs, sibling backends or unbound paths in starter advice.
        RuntimeArchitectureSupport observed = runtime is { UniqueManagedAdvicePackage: true }
            ? LlamaRuntimeArchitectureSupport.ObserveCanonicalStarterPackage(runtime.Directory, architecture)
            : RuntimeArchitectureSupport.Unknown;
        if (observed == RuntimeArchitectureSupport.NotListed)
            return Unverified("The inspected runtime package did not list the reported architecture. Compatibility remains unverified, regardless of the advertised build number.");

        // Keep the older advisory update path for a known, genuinely older build.
        // For new architectures there is no version table to substitute for evidence.
        if (observed == RuntimeArchitectureSupport.Unknown
            && runtime is not null && (runtime.UniqueManagedAdvicePackage || !string.IsNullOrWhiteSpace(runtime.Directory))
            && (requirement is null ? hasExactArchitecture
                : TryParseBuild(runtime.BuildTag) is not int nominal || nominal >= requirement.MinimumBuild))
            return Unverified("The configured runtime package could not be inspected with enough evidence to confirm the reported architecture.");
        return EvaluateObservation(requirement, architecture, runtime?.BuildTag,
            runtime?.Ownership ?? ComponentOwnership.SYSTEM_DETECTED, observed);
    }

    private static ModelRuntimeAssessment EvaluateObservation(ModelRuntimeRequirement? req, string? architecture,
        string? installedBuildTag, ComponentOwnership ownership, RuntimeArchitectureSupport dynamic)
    {
        if (dynamic == RuntimeArchitectureSupport.Listed)
            return new ModelRuntimeAssessment(RuntimeRequirementVerdict.Satisfied, string.Empty, false, req?.MinimumBuild,
                "the installed runtime lists the " + architecture!.Trim() + " architecture");
        if (req is null)
        {
            if (dynamic != RuntimeArchitectureSupport.NotListed)
                return new ModelRuntimeAssessment(RuntimeRequirementVerdict.NotApplicable, string.Empty, false);
            string provenance = "the " + architecture!.Trim() + " architecture is not listed in the installed runtime files";
            string text = "This model family (" + architecture.Trim() + ") is newer than the installed llama.cpp runtime: it does not list that architecture, so the model cannot load. ";
            return ownership == ComponentOwnership.PARUX_MANAGED
                ? new ModelRuntimeAssessment(RuntimeRequirementVerdict.NeedsRuntimeUpdate,
                    text + "PaRuX can propose updating its managed runtime; nothing changes until you approve it.", true, null, provenance)
                : new ModelRuntimeAssessment(RuntimeRequirementVerdict.NeedsUserAction,
                    text + "This runtime is not managed by PaRuX, so it will not be modified. Update it yourself or choose a PaRuX-managed runtime.", false, null, provenance);
        }

        int? installed = TryParseBuild(installedBuildTag);
        if (installed is int have && have >= req.MinimumBuild)
            return new ModelRuntimeAssessment(RuntimeRequirementVerdict.Satisfied, string.Empty, false, req.MinimumBuild, req.Provenance);

        bool managed = ownership == ComponentOwnership.PARUX_MANAGED;
        string state = installed is int h
            ? $"installed build b{h} is older than the b{req.MinimumBuild} it needs"
            : "the installed llama.cpp build could not be determined, so support cannot be confirmed";
        string basis = $"{req.DisplayName} needs a newer llama.cpp runtime: {state} (minimum {req.Provenance}). ";

        return managed
            ? new ModelRuntimeAssessment(RuntimeRequirementVerdict.NeedsRuntimeUpdate,
                basis + "PaRuX can propose updating its managed runtime; nothing changes until you approve it.",
                CanProposeManagedUpdate: true, req.MinimumBuild, req.Provenance)
            : new ModelRuntimeAssessment(RuntimeRequirementVerdict.NeedsUserAction,
                basis + "This runtime is not managed by PaRuX, so it will not be modified. Update it yourself or choose a PaRuX-managed runtime.",
                CanProposeManagedUpdate: false, req.MinimumBuild, req.Provenance);
    }
}
