using System.Text.RegularExpressions;

namespace PaRuX.Server;

/// <summary>Why a discovered repository or file is kept out. Pure and unit-tested; no network.</summary>
internal static class MediaDiscoveryPolicy
{
    /// <summary>Absolute ceiling for one checkpoint file. Hardware fit is judged separately, per PC, when shown.</summary>
    internal const long MaxFileBytes = 48L * 1024 * 1024 * 1024;
    /// <summary>Anything smaller is an adapter, VAE or text-encoder fragment, not a diffusion checkpoint.</summary>
    internal const long MinFileBytes = 200L * 1024 * 1024;
    internal const int MaxFilesPerRepo = 6;
    internal const int MaxCandidatesPerRepo = 4;

    private static readonly string[] BlockedLicenseMarkers =
        { "proprietary", "no-redist", "noredist", "research-only", "unknown", "none", "all-rights-reserved", "no-license" };

    internal const string UnverifiedAccessFlags = "unverified_access_flags";
    internal const string UnverifiedRepositoryLicense = "unverified_repository_license";
    internal const string UnverifiedRepositoryTags = "unverified_repository_tags";

    /// <summary>Refusal reason for a repository, or null when it may be inspected.</summary>
    internal static string? RepoRefusal(MediaRepoSummary repo)
    {
        if (repo.Private) return "private";
        if (repo.Disabled) return "disabled";
        if (repo.Gated == UnverifiedAccessFlags) return UnverifiedAccessFlags;
        if (!string.Equals(repo.Gated, "false", StringComparison.OrdinalIgnoreCase)) return "gated";
        if (repo.TagsUnverified) return UnverifiedRepositoryTags;
        if (repo.LicenseUnverified) return UnverifiedRepositoryLicense;
        return LicenseRefusal(repo.License, repo.LicenseName);
    }

    /// <summary>"unknown licence" or "non-redistributable licence" as a reason; null when the licence is declared and not blocked.</summary>
    internal static string? LicenseRefusal(string? license, string? licenseName)
    {
        string id = (license ?? string.Empty).Trim().ToLowerInvariant();
        if (id.Length == 0) return "unknown_license";
        if (id == "other")
        {
            // "other" is only usable when the card names the licence, and the name must not say it forbids redistribution.
            string name = (licenseName ?? string.Empty).Trim().ToLowerInvariant();
            if (name.Length == 0) return "unknown_license";
            return BlockedLicenseMarkers.Any(name.Contains) ? "non_redistributable_license" : null;
        }
        return BlockedLicenseMarkers.Any(id.Contains) ? "non_redistributable_license" : null;
    }

    // This is a conservative suggestion rule, not an independent licence verification.
    // Reviewable offers remain visible and the explicit download review is unchanged.
    internal static bool RequiresStandardSuggestionReview(MediaCatalogueVariant variant) =>
        variant.IsDiscovered && variant.Lane == "standard"
        && PaRuX.Contracts.ModelLicenseReviewRules.RequiresReview(variant.License, metadataRetrieved: true);

    internal static string DisplayLicense(string? license, string? licenseName) =>
        string.Equals(license, "other", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(licenseName)
            ? "other (" + licenseName!.Trim() + ")"
            : (license ?? string.Empty).Trim();

    private static readonly Regex GenericName = new(
        @"^(model|diffusion_pytorch_model|pytorch_model|unet|transformer|checkpoint|ckpt|weights|consolidated|ema|model_ema)([._\-]?(fp16|fp32|bf16|fp8|ema|nonema|non_ema|safe|v\d+|\d+))*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A file called model.safetensors would collide with every other such file in the managed checkpoint folder and make
    /// "installed" ambiguous, so discovery does not offer it.</summary>
    /// <summary>Why a discovered media file cannot run in PaRuX's managed ComfyUI yet, or null when its family loader is supported.
    /// Search results keep these files visible (so the owner knows they exist) but never offer them for download.</summary>
    internal static string? LiveExecutionBlock(string path, string? precision)
    {
        string name = Path.GetFileName(path ?? string.Empty);
        string lower = (path ?? string.Empty).ToLowerInvariant();
        if (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !ComfyGgufNodeService.VerifiedForGates())
            return "GGUF media models cannot run yet: the ComfyUI-GGUF loader is not installed and verified in the PaRuX-managed ComfyUI.";
        if (lower.Contains("mlx", StringComparison.Ordinal))
            return "MLX files are for Apple silicon and do not load in ComfyUI on Windows.";
        if (lower.Contains("convrot", StringComparison.Ordinal))
            return "INT8 ConvRot weights need a custom loader that PaRuX has not verified.";
        if (name.Equals("diffusion_pytorch_model.safetensors", StringComparison.OrdinalIgnoreCase))
            return "Diffusers-format component, not a single-file checkpoint that PaRuX workflows load.";
        if (string.IsNullOrWhiteSpace(precision) || precision.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return "The weight format could not be identified, so PaRuX cannot confirm it loads.";
        return null;
    }

    internal static bool IsGenericFileName(string fileName) =>
        GenericName.IsMatch(Path.GetFileNameWithoutExtension(fileName));

    private static readonly Regex ShardName = new(@"-\d{3,6}-of-\d{3,6}\.(safetensors|gguf)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Safetensors and GGUF diffusion checkpoint files worth inspecting: big enough to be a checkpoint, small enough
    /// to be usable, not a projector or shard.</summary>
    internal static IReadOnlyList<MediaRepoFile> SelectCheckpointFiles(
        IEnumerable<MediaRepoFile> files, out string? skipReason, string? pipelineTag = null,
        bool allowPipelineGenericNames = false, bool includeGguf = false)
    {
        skipReason = null;
        var all = files.Where(f =>
            (f.Path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
             || (includeGguf && f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)))
            && !Path.GetFileName(f.Path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)).ToList();
        if (all.Count == 0) { skipReason = "no_safetensors_file"; return Array.Empty<MediaRepoFile>(); }
        // "model-00001-of-00005.safetensors" is one slice of a multi-file checkpoint: alone it is not a runnable model.
        all.RemoveAll(f => ShardName.IsMatch(f.Path));
        if (all.Count == 0) { skipReason = "sharded_checkpoint"; return Array.Empty<MediaRepoFile>(); }
        var sized = all.Where(f => f.SizeBytes >= MinFileBytes && f.SizeBytes <= MaxFileBytes).ToList();
        if (sized.Count == 0) { skipReason = all.Any(f => f.SizeBytes > MaxFileBytes) ? "file_too_large" : "no_checkpoint_sized_file"; return sized; }
        bool hasClearPipeline = CapabilitiesForPipelineTag(pipelineTag).Count > 0;
        var usable = sized.Where(f =>
        {
            string fileName = f.Path[(f.Path.LastIndexOf('/') + 1)..];
            bool genericAllowed = hasClearPipeline && (allowPipelineGenericNames || f.Path.Contains('/', StringComparison.Ordinal));
            return (genericAllowed || !IsGenericFileName(fileName))
                && f.Path.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '+' or '(' or ')'));
        }).ToList();
        if (usable.Count == 0) { skipReason = "generic_or_unsafe_file_name"; return usable; }
        // A missing publisher hash keeps a result observation-only. Do not spend
        // all bounded header/candidate slots on those files before inspecting a
        // checkpoint that could pass the existing verified-download checks.
        var selected = usable.OrderByDescending(HasPublisherHash)
            .ThenByDescending(f => f.SizeBytes).Take(MaxFilesPerRepo).ToList();
        // The inspector stops after four viable files. Keep one smaller
        // pinned option inside that window instead of filling it entirely with
        // large variants. Size is only a diversity hint; the header, family,
        // license and per-PC fit gates still decide what can actually be used.
        int lightSlot = MaxCandidatesPerRepo - 1;
        if (usable.Count > MaxCandidatesPerRepo && HasPublisherHash(selected[lightSlot])
            && usable.Where(HasPublisherHash).MinBy(f => f.SizeBytes) is { } lighter
            && lighter.SizeBytes < selected[lightSlot].SizeBytes)
        {
            selected.Remove(lighter);
            selected.Insert(lightSlot, lighter);
            if (selected.Count > MaxFilesPerRepo) selected.RemoveAt(MaxFilesPerRepo);
        }
        return selected;

        static bool HasPublisherHash(MediaRepoFile f) => ModelDiscoveryIdentity.NormalizeSha256(f.Sha256) is not null;
    }

    /// <summary>Capabilities a Hugging Face pipeline tag implies, in priority order.</summary>
    internal static IReadOnlyList<string> CapabilitiesForPipelineTag(string? tag) => tag switch
    {
        "text-to-image" => new[] { "image.generate" },
        "image-to-image" => new[] { "image.edit" },
        "text-to-video" or "image-to-video" => new[] { "video.generate" },
        "text-to-audio" => new[] { "audio.music" },
        CutoutDiscoveryOffer.Pipeline => new[] { CutoutDiscoveryOffer.Capability },
        _ => Array.Empty<string>()
    };

    /// <summary>The capability a registry family runs for a repository's pipeline tag, or null when the family does not run that kind
    /// of job (for example an edit-only family in a text-to-image repository).</summary>
    internal static bool IsSingleFileDiscoverable(string? familyId) =>
        // The curated Wan 14B entry has two reviewed experts, its native
        // hardware floor and an explicit-only policy. A generic discovered
        // file has none of that pair evidence and must not enter this graph.
        familyId != VideoFamilyContracts.Wan14B.FamilyId;

    internal static string? ResolveCapability(RegistryFamily family, string? pipelineTag)
    {
        if (!IsSingleFileDiscoverable(family.Id)) return null;
        foreach (string capability in CapabilitiesForPipelineTag(pipelineTag))
        {
            string? pipeline = MediaCatalogue.PipelineOf(capability);
            if (pipeline is not null && family.Pipelines.Contains(pipeline, StringComparer.Ordinal)) return capability;
        }
        return null;
    }

    /// <summary>Strengths from the closed vocabulary, inferred only from the repository's own tags and name.</summary>
    internal static List<string> InferStrengths(IEnumerable<string> tags, string repoId)
    {
        string text = " " + string.Join(' ', tags).ToLowerInvariant() + " " + repoId.ToLowerInvariant().Replace('/', ' ').Replace('-', ' ').Replace('_', ' ') + " ";
        var result = new List<string>();
        if (Regex.IsMatch(text, @"\b(anime|manga|waifu)\b")) result.Add("anime");
        if (Regex.IsMatch(text, @"\b(illustration|illustrious|comic|painting)\b")) result.Add("illustration");
        if (Regex.IsMatch(text, @"\b(photoreal|photorealistic|realistic|realism|photography)\b")) result.Add("photoreal");
        if (Regex.IsMatch(text, @"\b(turbo|lightning|schnell|distilled|lcm|fast)\b")) result.Add("fast");
        if (Regex.IsMatch(text, @"\b(cinematic)\b")) result.Add("cinematic");
        if (Regex.IsMatch(text, @"\b(typography|text rendering)\b")) result.Add("text-rendering");
        return result;
    }
}

/// <summary>Lane classification from the repository's own words. Standard is the default; Uncensored needs explicit, affirmative
/// evidence and that evidence is stored. A negated mention ("does not generate NSFW", "safety filter enabled") is not evidence.</summary>
internal static class MediaLaneClassifier
{
    private static readonly string[] TagEvidence = { "uncensored", "nsfw", "abliterated", "unfiltered", "not-for-all-audiences" };

    private static readonly Regex Evidence = new(
        @"\b(uncensored|abliterated|unfiltered|no (?:safety|content|nsfw) filters?|without (?:any )?(?:safety|content|nsfw) filters?|no safety checker|safety checker (?:removed|disabled)|nsfw)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Negation = new(
        @"(\bno\b|\bnot\b|n't\b|\bnever\b|\bavoid|\bprohibit|\bforbid|\bfilter(?:ed|s|ing)?\b|\bblock|\bsafe\b|\bsfw\b|\bsafety\b|\bwithout\b|\bexclude|\bremov|\bban|\bmoderat|\brefus|\bnon[- ])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (string Lane, string? Evidence) Classify(IEnumerable<string> tags, string? modelCard, string repoId)
    {
        foreach (string tag in tags)
        {
            string t = tag.Trim().ToLowerInvariant();
            if (TagEvidence.Contains(t)) return ("uncensored", "repository tag \"" + t + "\"");
        }
        string name = repoId[(repoId.IndexOf('/') + 1)..];
        Match nameMatch = Evidence.Match(name.Replace('-', ' ').Replace('_', ' '));
        if (nameMatch.Success)
            return ("uncensored", "repository name contains \"" + nameMatch.Value.ToLowerInvariant() + "\"");

        if (!string.IsNullOrWhiteSpace(modelCard))
        {
            string text = modelCard!.Length > 64 * 1024 ? modelCard[..(64 * 1024)] : modelCard;
            foreach (Match m in Evidence.Matches(text))
            {
                if (NegatedIn(text, m)) continue;
                return ("uncensored", "model card says \"" + Snippet(text, m) + "\"");
            }
        }
        return ("standard", null);
    }

    private static bool NegatedIn(string text, Match m)
    {
        int start = Math.Max(0, m.Index - 48);
        string before = text.Substring(start, m.Index - start);
        // Only the clause the phrase sits in counts, not an earlier sentence.
        int cut = Math.Max(before.LastIndexOfAny(new[] { '.', '\n', ';', '!', '?' }), -1);
        before = before[(cut + 1)..];
        int endLen = Math.Min(24, text.Length - (m.Index + m.Length));
        string after = text.Substring(m.Index + m.Length, endLen);
        int cutAfter = after.IndexOfAny(new[] { '.', '\n', ';', '!', '?' });
        if (cutAfter >= 0) after = after[..cutAfter];
        return Negation.IsMatch(before) || Regex.IsMatch(after, @"\b(is|are) (?:not |un)?(?:allowed|supported|filtered|prohibited|blocked|removed|excluded)|\bfilter|\bnot\b|\bprohibit", RegexOptions.IgnoreCase);
    }

    private static string Snippet(string text, Match m)
    {
        int from = Math.Max(0, m.Index - 30), to = Math.Min(text.Length, m.Index + m.Length + 30);
        return Regex.Replace(text[from..to], @"\s+", " ").Trim();
    }
}
