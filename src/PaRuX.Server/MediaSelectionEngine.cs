using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One catalogue variant evaluated on this PC.</summary>
internal sealed record MediaEvaluatedVariant(
    MediaCatalogueFamily Family, MediaCatalogueVariant Variant, MediaFitResult Fit, bool Installed, bool Eligible, double? LastJobSeconds, bool GgufLoaderUnavailable = false)
{
    /// <summary>Whether this variant can be reviewed and selected manually for this hardware.</summary>
    internal bool Selectable => Family.IsSupported
        && !GgufLoaderUnavailable
        && Fit.Class != MediaFitClass.TooLarge;

    /// <summary>Opt-in variants remain visible but are never implicit defaults or suggestions.</summary>
    internal bool AutomaticCandidate => Selectable && Family.AutoSelect;
}

internal sealed record MediaSelection(
    string Capability, string Lane,
    IReadOnlyList<MediaEvaluatedVariant> Ranked,
    MediaEvaluatedVariant? Recommended,
    MediaEvaluatedVariant? Automatic,
    IReadOnlyList<string> Trace,
    string Explanation)
{
    internal UiNote? ExplanationNote { get; init; }
}

/// <summary>
/// Chooses the best media model per capability for this PC. Order: fit rank (Fits or a light offload of at most 2 GB, then a
/// heavier Offload, then Unknown; TooLarge never), then the
/// catalogue's DECLARED quality tier (not a measurement), then installed locally, then the faster last measured job time when both
/// have one, then smaller size. Pure: every input is passed in, so the matrix is testable without disk or GPU.
/// </summary>
internal static class MediaSelectionEngine
{
    internal static MediaEvaluatedVariant Evaluate(
        MediaCatalogue catalogue, MediaCatalogueFamily family, MediaCatalogueVariant variant, MediaHardware hw,
        ISet<string> installedFiles, Func<string, double?> lastJobSeconds, Func<string, bool>? eligible = null,
        Func<bool>? ggufLoaderVerified = null)
    {
        MediaFitResult fit = EstimateFit(catalogue, family, variant, hw);
        bool installed = installedFiles.Contains(variant.FileName);
        bool ok = installed && (eligible?.Invoke(variant.FileName) ?? true);
        double? observed = installed && ok ? lastJobSeconds(variant.FileName) : null;
        return new MediaEvaluatedVariant(family, variant, fit, installed, ok,
            observed is { } seconds && double.IsFinite(seconds) && seconds > 0 ? seconds : null,
            MediaCheckpointResolution.IsGguf(variant.FileName) && !(ggufLoaderVerified ?? ComfyGgufNodeService.VerifiedForGates)());
    }

    internal static MediaFitResult EstimateFit(MediaCatalogue catalogue, MediaCatalogueFamily family,
        MediaCatalogueVariant variant, MediaHardware hw)
    {
        MediaCatalogueCapability cap = catalogue.CapabilityOf(family.Capability)!;
        // A family that caps its own jobs (Wan 2.2 14B: 832x480, 33 frames) is estimated for that job, not the capability default.
        MediaJobShape job = family.DefaultJob ?? cap.DefaultJob;
        var input = new MediaFitInput(family.Capability, variant.Precision, family.ParametersBillion, variant.SizeBytes,
            (long)(family.TextEncoderGb * 1024 * 1024 * 1024), (long)(family.VaeGb * 1024 * 1024 * 1024),
            job.Megapixels, job.Frames, job.Seconds);
        return ApplyHardwareFloor(MediaFitEstimator.Estimate(input, hw), family.MinimumHardware, hw);
    }

    /// <summary>A measured family floor overrides the arithmetic estimate: below it the family is TooLarge, whatever the sum says.
    /// Unknown hardware stays as estimated (fit is not claimed either way).</summary>
    internal static MediaFitResult ApplyHardwareFloor(MediaFitResult fit, MediaHardwareFloor? floor, MediaHardware hw)
    {
        if (floor is null || fit.Class == MediaFitClass.TooLarge) return fit;
        const double gib = 1024.0 * 1024 * 1024;
        if (floor.VramGb is { } minVram && hw.VramBytes is { } vram && vram < minVram * gib)
            return fit with { Class = MediaFitClass.TooLarge, Reason = $"Needs a GPU with at least {minVram:0.#} GB of video memory ({floor.Evidence}); this PC has {vram / gib:0.#} GB." };
        if (floor.RamGb is { } minRam && hw.RamBytes is { } ram && ram < minRam * gib)
            return fit with { Class = MediaFitClass.TooLarge, Reason = $"Needs at least {minRam:0.#} GB of system RAM ({floor.Evidence}); this PC has {ram / gib:0.#} GB." };
        return fit;
    }

    internal static int Compare(MediaEvaluatedVariant a, MediaEvaluatedVariant b)
    {
        int c = a.Selectable.CompareTo(b.Selectable) * -1;
        if (c != 0) return c;
        // Keep manual-only cards visible after the automatic candidates.
        // Ranking them never grants eligibility for automatic selection.
        c = b.Family.AutoSelect.CompareTo(a.Family.AutoSelect);
        if (c != 0) return c;
        c = a.Fit.Rank.CompareTo(b.Fit.Rank);
        if (c != 0) return c;
        c = b.Variant.Tier.CompareTo(a.Variant.Tier);
        if (c != 0) return c;
        c = b.Installed.CompareTo(a.Installed);
        if (c != 0) return c;
        c = CompareEvidence(a, b);
        if (c != 0) return c;
        c = a.Fit.WeightBytes.CompareTo(b.Fit.WeightBytes);
        return c != 0 ? c : string.CompareOrdinal(a.Variant.Id, b.Variant.Id);
    }

    /// <summary>At equal fit/tier/style, use the admitted local timing when reported. Among unmeasured discoveries,
    /// use public demand and recency rather than the artificial floor or the checkpoint's file name.</summary>
    internal static int CompareEvidence(MediaEvaluatedVariant a, MediaEvaluatedVariant b)
    {
        if (a.LastJobSeconds.HasValue != b.LastJobSeconds.HasValue)
            return b.LastJobSeconds.HasValue.CompareTo(a.LastJobSeconds.HasValue);
        if (a.LastJobSeconds is { } sa && b.LastJobSeconds is { } sb && sa != sb)
            return sa.CompareTo(sb);
        if (a.Variant.IsDiscovered != b.Variant.IsDiscovered)
            return a.Variant.IsDiscovered.CompareTo(b.Variant.IsDiscovered);
        if (a.Variant.Discovery != null && b.Variant.Discovery != null)
            return MediaDiscoveryRanking.Compare(a, b);
        return 0;
    }

    internal static MediaSelection Select(
        MediaCatalogue catalogue, string capability, string lane, MediaHardware hw,
        ISet<string> installedFiles, Func<string, double?> lastJobSeconds, Func<string, bool>? eligible = null,
        bool discoveredUsable = true, Func<MediaCatalogueVariant, bool>? currentDiscoveryOffer = null,
        Func<bool>? ggufLoaderVerified = null)
    {
        // Comparisons and recommendations must use one observation, not a moving sort key.
        var loader = new Lazy<bool>(ggufLoaderVerified ?? ComfyGgufNodeService.VerifiedForGates);
        var all = catalogue.VariantsFor(capability)
            .Select(x => Evaluate(catalogue, x.Family, x.Variant, hw, installedFiles, lastJobSeconds, eligible, () => loader.Value))
            .ToList();
        all.Sort(Compare);
        var trace = new List<string>();

        MediaEvaluatedVariant? Best(string l, bool installedOnly) => all.FirstOrDefault(v =>
            v.Variant.Lane == l && v.AutomaticCandidate
            && (!v.Variant.IsDiscovered || v.Installed
                || (!MediaDiscoveryPolicy.RequiresStandardSuggestionReview(v.Variant) && discoveredUsable
                    && (currentDiscoveryOffer?.Invoke(v.Variant) ?? true)))
            && (!installedOnly || (v.Installed && v.Eligible)));

        MediaEvaluatedVariant? recommended = Best(lane, false);
        if (recommended is null) trace.Add($"no_{lane}_variant_runnable_on_this_pc");

        MediaEvaluatedVariant? automatic = Best(lane, true);
        if (automatic is null && lane != "standard")
        {
            trace.Add($"no_installed_{lane}_variant:fallback_standard");
            automatic = Best("standard", true);
        }
        if (automatic is null) trace.Add("no_installed_catalogue_model:workflow_default");

        string explanation = automatic is null
            ? $"Automatic keeps the workflow default for {capability}: no installed catalogue model is both runnable by PaRuX and fits this PC."
            : $"Automatic uses {automatic.Variant.Title} for {capability}: {FitSentence(automatic)} "
              + (automatic.Variant.IsDiscovered ? "publisher discovery, no quality tier claimed"
                   : $"declared tier {automatic.Variant.Tier} of 5")
              + (automatic.LastJobSeconds is { } s ? $", last measured job {s:0.#} s." : ", no comparable local job timing.");
        UiNote explanationNote = automatic is null
            ? UiNote.Of("auto_default", capability)
            : UiNote.Of("auto_uses", automatic.Variant.Title, capability).Then(UiNote.Of("auto_fit_" + automatic.Fit.Class))
                .Then(automatic.Variant.IsDiscovered ? UiNote.Of("auto_discovered")
                    : UiNote.Of("auto_tier", automatic.Variant.Tier.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                .Then(automatic.LastJobSeconds is { } seconds ? UiNote.Of("auto_last_job", seconds.ToString("0.#")) : UiNote.Of("auto_no_timing"));
        return new MediaSelection(capability, lane, all, recommended, automatic, trace, explanation) { ExplanationNote = explanationNote };
    }

    internal static string FitSentence(MediaEvaluatedVariant v) => v.Fit.Class switch
    {
        MediaFitClass.Fits => "fits this GPU,",
        MediaFitClass.Offload => "runs with offloading (slower),",
        MediaFitClass.Unknown => "fit unknown on this PC,",
        _ => "too large for this PC,"
    };

    /// <summary>Codes for the sentences of <see cref="ReasonFor"/>, in the same order; null when the fit carries none.</summary>
    internal static UiNote? ReasonNoteFor(MediaEvaluatedVariant v, bool isRecommended, bool unsupportedGguf)
    {
        if (v.Fit.Note is not { } fit) return null;
        UiNote run = unsupportedGguf ? UiNote.Of("gguf_unsupported")
            : !v.Family.IsSupported ? UiNote.Of("family_unsupported", v.Family.Id, v.Family.Reason ?? string.Empty)
            : v.Variant.IsDiscovered ? UiNote.Of("run_discovered")
            : UiNote.Of(v.Family.AutoSelect ? "run_ready" : "run_explicit");
        UiNote claim = v.Variant.Discovery is { } d
            ? UiNote.Of("found_on_hf", MediaDiscoveryCatalogue.N(d.Downloads), MediaDiscoveryCatalogue.N(d.Likes))
            : UiNote.Of("declared_tier", v.Variant.Tier.ToString(System.Globalization.CultureInfo.InvariantCulture));
        UiNote body = fit.Then(claim).Then(run);
        return isRecommended ? UiNote.Of("best_fit").Then(body) : body;
    }

    /// <summary>The card reason uses the same GGUF dependency decision as its support and download fields.</summary>
    internal static string ReasonFor(MediaEvaluatedVariant v, bool isRecommended, bool unsupportedGguf)
    {
        string head = isRecommended ? "Best fit for this PC: " : string.Empty;
        string run = unsupportedGguf
            ? MediaCheckpointResolution.GgufUnavailableMessage
            : !v.Family.IsSupported
            ? "PaRuX cannot run this family yet: " + (v.Family.Reason ?? "workflow unavailable") + "."
            : v.Variant.IsDiscovered
                ? "Discovered candidate; verify workflow compatibility."
                : v.Family.AutoSelect ? "PaRuX can run it." : "Requires explicit model selection.";
        if (v.Variant.Discovery is { } d)
            return $"{head}{v.Fit.Reason} Found on Hugging Face ({MediaDiscoveryCatalogue.N(d.Downloads)} downloads, {MediaDiscoveryCatalogue.N(d.Likes)} likes as published): {d.SourceLabel}, no tier claimed. {run}";
        return $"{head}{v.Fit.Reason} Declared tier {v.Variant.Tier} of 5 (declared, not measured). {run}";
    }
}
