using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PaRuX.Server;

internal sealed record MediaJobShape(double Megapixels, int Frames, double Seconds);

internal sealed record MediaCatalogueCapability(string Id, string Label, MediaJobShape DefaultJob);

/// <summary>Provenance of a variant that was discovered on Hugging Face instead of curated: popularity and recency drive the
/// "best proposed" ordering; none of it is quality evidence.</summary>
internal sealed record MediaDiscoveryMeta(long Downloads, long Likes, DateTime? LastModifiedUtc, string SourceLabel,
    DateTime? LastObservedUtc = null);

/// <summary>Sampler settings a checkpoint's own model card recommends. Each field is optional; an absent one keeps the template value.</summary>
internal sealed record MediaSamplingHint(int? Steps, double? Cfg, string? Sampler, string? Scheduler);

internal sealed record MediaCatalogueVariant(
    string Id, string Title, string Lane, string? LaneEvidence, string Precision, string? Repository, string? Path,
    string FileName, long? SizeBytes, string SizeBasis, string License, int Tier, bool ListingVerified, bool Bundled,
    string BaseCompat, IReadOnlyList<string> AdditionalFiles, string? Revision = null, string? Sha256 = null,
    MediaSamplingHint? Sampling = null, string? PromptPrefix = null, MediaDiscoveryMeta? Discovery = null)
{
    internal bool IsDiscovered => Discovery is not null;
    /// <summary>Discovered offers share the immutable, escaped publisher URL used by explicit discovery search.</summary>
    internal string? DownloadUrl
    {
        get
        {
            if (Repository is not { } repo || Path is not { } path) return null;
            if (!IsDiscovered) return $"https://huggingface.co/{repo}/resolve/{Revision ?? "main"}/{path}";
            return Revision is { } revision && PaRuX.Contracts.ModelRevisionIdentity.IsValid(revision)
                && ModelDiscoveryIdentity.IsSafeRepoId(repo) && ModelDiscoveryIdentity.IsSafeRepoFilePath(path)
                ? ModelDiscoveryIdentity.PinnedUrl(repo, revision, path)
                : null;
        }
    }
}

/// <summary>A measured hardware floor below which a family is not offered (GiB, as Windows reports memory). Null = no floor.</summary>
internal sealed record MediaHardwareFloor(double? VramGb, double? RamGb, string Evidence);

internal sealed record MediaCatalogueFamily(
    string Id, string DisplayName, string Capability, string Support, string? Reason, string? RegistryFamily,
    double ParametersBillion, double TextEncoderGb, double VaeGb, IReadOnlyList<MediaCatalogueVariant> Variants,
    IReadOnlyList<string>? DeclaredStrengths = null, MediaHardwareFloor? MinimumHardware = null, MediaJobShape? DefaultJob = null,
    bool AutoSelect = true)
{
    /// <summary>What this family is declared to be good at (see <see cref="MediaCatalogue.Strengths"/>); empty when undeclared.</summary>
    internal IReadOnlyList<string> Strengths => DeclaredStrengths ?? Array.Empty<string>();
    internal bool IsSupported => Support == "supported";
}

/// <summary>
/// The versioned, additive media catalogue (embedded JSON). Validated completely at load so a broken entry never reaches the UI:
/// supported families must map to a supported companion-registry family with a workflow template, resolver-only families must
/// give a reason, uncensored entries must carry lane evidence, and an exact size may only be claimed for a verified listing.
/// </summary>
internal sealed class MediaCatalogue
{
    public const string ResourceName = "PaRuX.Server.Assets.media.media-catalogue.json";
    internal const int SupportedSchemaVersion = 1;
    internal static readonly string[] Lanes = { "standard", "uncensored" };
    /// <summary>Closed vocabulary for the optional per-family "strengths" array; the prompt hints in MediaPromptStyleHints use the same ids.</summary>
    internal static readonly string[] Strengths = { "photoreal", "anime", "illustration", "text-rendering", "fast", "editing", "cinematic" };
    internal static readonly string[] CapabilityIds = { "image.generate", "image.edit", "video.generate", "audio.music", "audio.speak", "audio.transcribe" };
    private static readonly Regex IdPattern = new(@"^[a-z0-9][a-z0-9.\-]{0,59}$", RegexOptions.CultureInvariant);
    private static readonly Regex SamplerNamePattern = new(@"^[a-z0-9_]{1,40}$", RegexOptions.CultureInvariant);
    private static readonly Regex RepoPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]*/[A-Za-z0-9][A-Za-z0-9._\-]*$", RegexOptions.CultureInvariant);
    private static readonly Lazy<MediaCatalogue> ShippedCatalogue = new(LoadShipped);

    public int Version { get; }
    public IReadOnlyList<MediaCatalogueCapability> Capabilities { get; }
    public IReadOnlyList<MediaCatalogueFamily> Families { get; }

    internal MediaCatalogue(int version, IReadOnlyList<MediaCatalogueCapability> caps, IReadOnlyList<MediaCatalogueFamily> families)
    { Version = version; Capabilities = caps; Families = families; }

    public static MediaCatalogue Shipped => ShippedCatalogue.Value;

    private static MediaCatalogue LoadShipped()
    {
        using Stream? s = typeof(MediaCatalogue).Assembly.GetManifestResourceStream(ResourceName);
        if (s is null) throw new InvalidDataException("The embedded media catalogue is missing.");
        using var r = new StreamReader(s);
        return Parse(r.ReadToEnd(), MediaCompanionRegistry.Shipped);
    }

    /// <summary>The catalogue variant listed under this file name, or null (a file the catalogue does not list).</summary>
    internal (MediaCatalogueFamily Family, MediaCatalogueVariant Variant)? FindByFileName(string fileName)
    {
        foreach (MediaCatalogueFamily family in Families)
            foreach (MediaCatalogueVariant variant in family.Variants)
                if (string.Equals(variant.FileName, fileName, StringComparison.OrdinalIgnoreCase)) return (family, variant);
        return null;
    }
    /// <summary>The media job type (companion-registry pipeline) a ComfyUI capability is submitted as. Audio models are managed by their own engines.</summary>
    internal static string? PipelineOf(string capability) => capability switch
    {
        "image.generate" => "image",
        "image.edit" => "edit",
        "video.generate" => "video",
        _ => null
    };

    /// <summary>This catalogue plus unambiguous discovered families. Curated names and publisher paths
    /// take precedence. Different discovery rows cannot silently share a locally addressed checkpoint.</summary>
    internal MediaCatalogue WithDiscovered(IEnumerable<MediaCatalogueFamily> discovered)
    {
        static string? SourcePath(MediaCatalogueVariant variant) =>
            variant.Repository != null && variant.Path != null ? variant.Repository + "/" + variant.Path : null;

        var curated = Families.SelectMany(f => f.Variants).ToArray();
        var curatedNames = curated.Select(v => v.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var curatedPaths = curated.Select(SourcePath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var curatedIds = curated.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);

        var eligible = discovered.Where(family => Capabilities.Any(c => c.Id == family.Capability))
            .Select(family => family with
            {
                Variants = family.Variants.Where(v => !curatedNames.Contains(v.FileName) && !curatedIds.Contains(v.Id)
                    && (SourcePath(v) is not { } path || !curatedPaths.Contains(path))).ToArray()
            }).ToArray();
        var variants = eligible.SelectMany(f => f.Variants).ToArray();
        // Count before merging: neither family order nor popularity proves which source owns
        // a basename. Do not retain the first claim or conflate two different pinned offers.
        static HashSet<string> Conflicts(IEnumerable<string> keys, StringComparer comparer) =>
            keys.GroupBy(key => key, comparer).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(comparer);

        var conflictingNames = Conflicts(variants.Select(v => v.FileName), StringComparer.OrdinalIgnoreCase);
        var conflictingPaths = Conflicts(variants.Select(SourcePath).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        var conflictingIds = Conflicts(variants.Select(v => v.Id), StringComparer.Ordinal);

        var merged = new List<MediaCatalogueFamily>(Families);
        foreach (MediaCatalogueFamily family in eligible)
        {
            var keep = family.Variants.Where(v => !conflictingNames.Contains(v.FileName) && !conflictingIds.Contains(v.Id)
                && (SourcePath(v) is not { } path || !conflictingPaths.Contains(path))).ToArray();
            if (keep.Length > 0) merged.Add(family with { Variants = keep });
        }
        return new MediaCatalogue(Version, Capabilities, merged);
    }

    internal MediaCatalogueCapability? CapabilityOf(string id) => Capabilities.FirstOrDefault(c => c.Id == id);

    internal IEnumerable<(MediaCatalogueFamily Family, MediaCatalogueVariant Variant)> VariantsFor(string capability) =>
        Families.Where(f => f.Capability == capability).SelectMany(f => f.Variants.Select(v => (f, v)));

    public static MediaCatalogue Parse(string json, MediaCompanionRegistry registry)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException ex) { throw new InvalidDataException("Media catalogue is not valid JSON: " + ex.Message); }

        if (Int(root, "schemaVersion", "catalogue") != SupportedSchemaVersion)
            throw new InvalidDataException("Media catalogue schemaVersion is not supported.");
        int version = Int(root, "catalogueVersion", "catalogue");
        if (version < 1) throw new InvalidDataException("catalogueVersion must be at least 1.");

        var caps = new List<MediaCatalogueCapability>();
        foreach (JsonElement c in Arr(root, "capabilities", "catalogue"))
        {
            string id = Str(c, "id", "capability");
            if (!CapabilityIds.Contains(id)) throw new InvalidDataException($"Unknown capability \"{id}\".");
            if (caps.Any(x => x.Id == id)) throw new InvalidDataException($"Duplicate capability \"{id}\".");
            JsonElement job = c.GetProperty("defaultJob");
            caps.Add(new(id, Str(c, "label", id), new(Dbl(job, "megapixels", id), Int(job, "frames", id), Dbl(job, "seconds", id))));
        }

        var families = new List<MediaCatalogueFamily>();
        var variantIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement f in Arr(root, "families", "catalogue"))
        {
            string fid = Str(f, "id", "family");
            string where = "family " + fid;
            if (!IdPattern.IsMatch(fid)) throw new InvalidDataException($"Bad family id \"{fid}\".");
            if (families.Any(x => x.Id == fid)) throw new InvalidDataException($"Duplicate family \"{fid}\".");
            string cap = Str(f, "capability", where);
            if (caps.All(c => c.Id != cap)) throw new InvalidDataException($"{where}: capability \"{cap}\" is not declared.");
            string support = Str(f, "support", where);
            if (support is not ("supported" or "resolver_only")) throw new InvalidDataException($"{where}: support must be supported or resolver_only.");
            string? reason = OptStr(f, "reason");
            string? regFamily = OptStr(f, "registryFamily");
            if (support == "supported")
            {
                string? pipeline = PipelineOf(cap);
                if (pipeline is null)
                    throw new InvalidDataException($"{where}: capability \"{cap}\" has no runnable pipeline.");
                RegistryFamily? rf = registry.Families.FirstOrDefault(x => x.Id == regFamily);
                if (rf is null || !rf.IsSupported || string.IsNullOrEmpty(rf.TemplateFile))
                    throw new InvalidDataException($"{where}: a supported family must map to a supported companion-registry family with a workflow template.");
                if (!rf.Pipelines.Contains(pipeline, StringComparer.Ordinal))
                    throw new InvalidDataException($"{where}: capability \"{cap}\" is not a pipeline the companion-registry family \"{rf.Id}\" runs.");
            }
            else if (string.IsNullOrWhiteSpace(reason))
                throw new InvalidDataException($"{where}: a resolver_only family must state an honest reason.");

            double paramsB = Dbl(f, "parametersBillion", where);
            if (paramsB <= 0) throw new InvalidDataException($"{where}: parametersBillion must be positive.");
            var variants = new List<MediaCatalogueVariant>();
            foreach (JsonElement v in Arr(f, "variants", where))
            {
                string vid = Str(v, "id", where);
                string vw = $"{where} variant {vid}";
                if (!IdPattern.IsMatch(vid) || !variantIds.Add(vid)) throw new InvalidDataException($"{vw}: id is invalid or duplicated.");
                string lane = Str(v, "lane", vw);
                if (!Lanes.Contains(lane)) throw new InvalidDataException($"{vw}: lane must be standard or uncensored.");
                string? laneEvidence = OptStr(v, "laneEvidence");
                if (lane == "uncensored" && string.IsNullOrWhiteSpace(laneEvidence))
                    throw new InvalidDataException($"{vw}: an uncensored entry must carry laneEvidence from the repository itself.");
                string precision = Str(v, "precision", vw);
                if (MediaFitEstimator.BytesPerParameter(precision) is null) throw new InvalidDataException($"{vw}: precision \"{precision}\" has no size rule.");
                string? repo = OptStr(v, "repository");
                if (repo is not null && !RepoPattern.IsMatch(repo)) throw new InvalidDataException($"{vw}: repository is not owner/name.");
                string? path = OptStr(v, "path");
                string fileName = Str(v, "fileName", vw);
                if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
                    throw new InvalidDataException($"{vw}: fileName must be a bare file name.");
                if (path is not null && (path.Contains("..") || path.StartsWith('/') || !path.EndsWith(fileName, StringComparison.Ordinal)))
                    throw new InvalidDataException($"{vw}: path must be a relative repository path ending in fileName.");
                bool verified = v.TryGetProperty("listingVerified", out JsonElement lv) && lv.GetBoolean();
                bool bundled = v.TryGetProperty("bundled", out JsonElement bu) && bu.GetBoolean();
                long? size = v.TryGetProperty("sizeBytes", out JsonElement sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : null;
                string sizeBasis = Str(v, "sizeBasis", vw);
                if (sizeBasis is not ("exact_listing" or "derived_from_parameters")) throw new InvalidDataException($"{vw}: unknown sizeBasis.");
                if ((sizeBasis == "exact_listing") != (size is > 0)) throw new InvalidDataException($"{vw}: an exact size needs exact_listing basis and the reverse.");
                if (verified && (repo is null || path is null || size is null)) throw new InvalidDataException($"{vw}: a verified listing needs repository, path and size.");
                if (!verified && size is not null) throw new InvalidDataException($"{vw}: an unverified listing must not claim an exact size.");
                string license = Str(v, "license", vw);
                int tier = Int(v, "tier", vw);
                if (tier is < 1 or > 5) throw new InvalidDataException($"{vw}: tier must be 1-5.");
                string? revision = OptStr(v, "revision");
                if (revision is not null && !System.Text.RegularExpressions.Regex.IsMatch(revision, "^[0-9a-f]{40}$"))
                    throw new InvalidDataException($"{vw}: revision must be a 40-character lowercase commit SHA.");
                string? sha256 = OptStr(v, "sha256");
                if (sha256 is not null && !System.Text.RegularExpressions.Regex.IsMatch(sha256, "^[0-9a-f]{64}$"))
                    throw new InvalidDataException($"{vw}: sha256 must be 64 lowercase hex characters.");
                if (sha256 is not null && revision is null)
                    throw new InvalidDataException($"{vw}: a pinned sha256 needs the commit revision it belongs to.");
                var extra = new List<string>();
                if (v.TryGetProperty("additionalFiles", out JsonElement af))
                    foreach (JsonElement e in af.EnumerateArray()) extra.Add(e.GetString() ?? string.Empty);
                MediaSamplingHint? sampling = null;
                if (v.TryGetProperty("sampling", out JsonElement sm))
                {
                    if (sm.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{vw}: sampling must be an object.");
                    int? steps = sm.TryGetProperty("steps", out JsonElement stepsEl) && stepsEl.ValueKind == JsonValueKind.Number ? stepsEl.GetInt32() : null;
                    double? cfg = sm.TryGetProperty("cfg", out JsonElement cf) && cf.ValueKind == JsonValueKind.Number ? cf.GetDouble() : null;
                    string? sampler = OptStr(sm, "sampler");
                    string? scheduler = OptStr(sm, "scheduler");
                    if (steps is < 1 or > 200) throw new InvalidDataException($"{vw}: sampling.steps must be 1-200.");
                    if (cfg is < 0 or > 30) throw new InvalidDataException($"{vw}: sampling.cfg must be 0-30.");
                    if (sampler is not null && !SamplerNamePattern.IsMatch(sampler)) throw new InvalidDataException($"{vw}: sampling.sampler is not a sampler name.");
                    if (scheduler is not null && !SamplerNamePattern.IsMatch(scheduler)) throw new InvalidDataException($"{vw}: sampling.scheduler is not a scheduler name.");
                    sampling = new MediaSamplingHint(steps, cfg, sampler, scheduler);
                }
                string? promptPrefix = OptStr(v, "promptPrefix");
                if (promptPrefix is not null && (promptPrefix.Length > 200 || promptPrefix.Any(char.IsControl)))
                    throw new InvalidDataException($"{vw}: promptPrefix must be one line of at most 200 characters.");
                variants.Add(new(vid, Str(v, "title", vw), lane, laneEvidence, precision, repo, path, fileName, size, sizeBasis, license, tier,
                    verified, bundled, Str(v, "baseCompat", vw), extra, revision, sha256, sampling, promptPrefix));
            }
            if (variants.Count == 0) throw new InvalidDataException($"{where}: has no variants.");
            var strengths = new List<string>();
            if (f.TryGetProperty("strengths", out JsonElement st))
            {
                if (st.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"{where}: strengths must be an array.");
                foreach (JsonElement e in st.EnumerateArray())
                {
                    string? sv = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (sv is null || !Strengths.Contains(sv)) throw new InvalidDataException($"{where}: unknown strength \"{sv}\".");
                    if (strengths.Contains(sv)) throw new InvalidDataException($"{where}: duplicate strength \"{sv}\".");
                    strengths.Add(sv);
                }
            }
            MediaHardwareFloor? floor = null;
            if (f.TryGetProperty("minimumHardware", out JsonElement mh))
            {
                if (mh.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{where}: minimumHardware must be an object.");
                double? vramGb = mh.TryGetProperty("vramGb", out JsonElement vg) && vg.ValueKind == JsonValueKind.Number ? vg.GetDouble() : null;
                double? ramGb = mh.TryGetProperty("ramGb", out JsonElement rg) && rg.ValueKind == JsonValueKind.Number ? rg.GetDouble() : null;
                if (vramGb is <= 0 or > 512 || ramGb is <= 0 or > 4096 || (vramGb is null && ramGb is null))
                    throw new InvalidDataException($"{where}: minimumHardware needs a positive vramGb and/or ramGb.");
                floor = new MediaHardwareFloor(vramGb, ramGb, Str(mh, "evidence", where + ".minimumHardware"));
            }
            MediaJobShape? defaultJob = null;
            if (f.TryGetProperty("defaultJob", out JsonElement dj))
            {
                defaultJob = new(Dbl(dj, "megapixels", where + ".defaultJob"), Int(dj, "frames", where + ".defaultJob"), Dbl(dj, "seconds", where + ".defaultJob"));
                if (defaultJob.Megapixels < 0 || defaultJob.Frames < 1 || defaultJob.Seconds < 0)
                    throw new InvalidDataException($"{where}: defaultJob must be non-negative with at least one frame.");
            }
            families.Add(new(fid, Str(f, "displayName", where), cap, support, reason, regFamily, paramsB,
                Dbl(f, "textEncoderGb", where), Dbl(f, "vaeGb", where), variants, strengths, floor, defaultJob,
                // "autoSelect": false = an opt-in family (runs when the user picks it, ranked after every auto-selectable family).
                !(f.TryGetProperty("autoSelect", out JsonElement au) && au.ValueKind == JsonValueKind.False)));
        }
        return new MediaCatalogue(version, caps, families);
    }

    private static string Str(JsonElement e, string name, string where) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()! : throw new InvalidDataException($"{where}: missing \"{name}\".");
    private static string? OptStr(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
    private static int Int(JsonElement e, string name, string where) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : throw new InvalidDataException($"{where}: missing number \"{name}\".");
    private static double Dbl(JsonElement e, string name, string where) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new InvalidDataException($"{where}: missing number \"{name}\".");
    private static IEnumerable<JsonElement> Arr(JsonElement e, string name, string where) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : throw new InvalidDataException($"{where}: missing array \"{name}\".");
}
