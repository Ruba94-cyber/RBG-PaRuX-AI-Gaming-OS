using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One-job selection by shipped catalogue variant ID, never by client-supplied path.
/// Does not mutate global routing, download models or change the owner's content lane.
/// Normal routing remains unchanged when no selection is provided.</summary>
internal static class MediaJobModelSelection
{
    internal sealed record Option(string Id, string Title, string Family, string Precision);
    internal sealed record Selection(Option Display, MediaCheckpointEffective Effective);

    internal static string? Normalize(string? id)
    {
        if (id == null || id.Length == 0) return null;
        if (id.Length > 60 || id[0] is not (>= 'a' and <= 'z' or >= '0' and <= '9') ||
            id.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')) ||
            id.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid media model selection ID.");
        return id;
    }

    internal static string Capability(string type) => type switch
    {
        "image" => ModelCapabilityIds.ImageGenerate,
        "video" => ModelCapabilityIds.VideoGenerate,
        "edit" => ModelCapabilityIds.ImageEdit,
        _ => throw new InvalidDataException("Explicit model choice is supported for image, video and edit jobs only.")
    };

    internal static bool AllowsExplicit(CapabilityModeOverride mode, string lane) =>
        (mode.Mode == ScopedRouteMode.Automatic || mode.Mode == ScopedRouteMode.Prefer)
        && (lane == MediaContentLanes.Standard || lane == MediaContentLanes.Automatic);

    // Pure policy seam: restrict candidates to known Standard variants that
    // are installed, match the graph's family and meet existing admission facts.
    internal static bool EligibleVariant(MediaCatalogueFamily family, MediaCatalogueVariant variant,
        MediaRoutingFacts facts, MediaHardware hardware, string capability)
    {
        if (!family.IsSupported || family.Capability != capability || variant.Lane != "standard" ||
            family.RegistryFamily == null || !variant.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ||
            !facts.InstalledFiles.Contains(variant.FileName, StringComparer.OrdinalIgnoreCase))
            return false;
        MediaRoutingFileFacts file = facts.Inspect(variant.FileName);
        if (!file.FamilyAllowed || file.FamilyId != family.RegistryFamily || file.SizeBytes <= 0 ||
            file.MissingCompanions.Count > 0 || file.RuntimeTooOld ||
            (facts.MemoryBudgetBytes is long budget && file.SizeBytes > budget)) return false;
        var installed = new HashSet<string>(facts.InstalledFiles, StringComparer.OrdinalIgnoreCase);
        var evaluation = MediaSelectionEngine.Evaluate(MediaCatalogue.Shipped, family, variant, hardware,
            installed, _ => null, _ => true);
        return evaluation.Selectable && evaluation.Eligible;
    }

    private static IReadOnlyList<Selection> Find(string type, string? id)
    {
        string capability = Capability(type);
        var mode = CapabilityRoutingPreferenceStore.GetCapabilityMode(capability, MediaCapabilityRouting.CapabilityModeRoot);
        if (!AllowsExplicit(mode, MediaContentLaneStore.Get())) return Array.Empty<Selection>();
        var facts = (MediaCapabilityRouting.FactsOverride ?? MediaCapabilityRouting.LiveFacts)(type);
        var (hardware, _, _) = MediaCatalogueLive.DetectHardware();
        var result = new List<Selection>();
        foreach (var (family, variant) in MediaCatalogue.Shipped.VariantsFor(capability))
        {
            if (id != null && !string.Equals(id, variant.Id, StringComparison.Ordinal)) continue;
            if (!EligibleVariant(family, variant, facts, hardware, capability)) continue;
            RegistryFamily? registry = MediaCompanionRegistry.Shipped.FindFamily(family.RegistryFamily!);
            if (registry is not { IsSupported: true, MainLoader: { } loader } ||
                !registry.Pipelines.Contains(type, StringComparer.Ordinal) ||
                registry.TemplateFor(type) is not string template) continue;
            string file = facts.InstalledFiles.Single(f => string.Equals(f, variant.FileName, StringComparison.OrdinalIgnoreCase));
            // Resolve in the intended loader folder; refuse ambiguous copies.
            string expected = Path.Combine(LocalAiPaths.MainModelFolderPath(loader.Folder), file);
            string actual = LocalAiPaths.MainModelPath(file);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(expected) ||
                (File.GetAttributes(expected) & FileAttributes.ReparsePoint) != 0 ||
                (File.Exists(Path.Combine(LocalAiPaths.DiffusionModelsPath, file)) &&
                 File.Exists(Path.Combine(LocalAiPaths.CheckpointsPath, file)))) continue;
            var routing = new MediaRoutingDecision(capability, ScopedRouteMode.Force, file, true, null,
                new[] { "explicit_job_model" }, "Explicit model selection for this job only.");
            var effective = new MediaCheckpointEffective(type, template, file, true,
                new[] { loader.ClassType + "." + loader.Input }, null, routing,
                registry.Id, loader.Node, loader.ClassType, loader.Input);
            result.Add(new(new Option(variant.Id, variant.Title, family.DisplayName, variant.Precision), effective));
        }
        // Never allow an ambiguous ID to resolve to a different checkpoint.
        return result.GroupBy(s => s.Display.Id, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .Select(g => g.Single()).OrderBy(s => s.Display.Title, StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
    }

    internal static IReadOnlyList<Option> List(string type) =>
        Find(type, null).Select(s => s.Display).ToArray();

    internal static MediaCheckpointEffective? Resolve(string type, string? rawId)
    {
        string? id = Normalize(rawId);
        if (id == null) return null;
        try
        {
            return Find(type, id).SingleOrDefault()?.Effective
                ?? throw new InvalidDataException("The selected model is no longer available for this job or is restricted by the PC's routing policy. Refresh the model list; no replacement was selected.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InvalidDataException("The selected model could not be verified. No replacement was selected.", ex);
        }
    }
}
