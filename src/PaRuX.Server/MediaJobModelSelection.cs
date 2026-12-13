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
        MediaRoutingFacts facts, MediaHardware hardware, string capability, string? resolvedName = null)
    {
        if (!family.IsSupported || family.Capability != capability || variant.Lane != "standard" ||
            family.RegistryFamily == null || !variant.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ||
            !facts.InstalledFiles.Contains(variant.FileName, StringComparer.OrdinalIgnoreCase))
            return false;
        MediaRoutingFileFacts file = facts.Inspect(resolvedName ?? variant.FileName);
        if (!file.FamilyAllowed || file.FamilyId != family.RegistryFamily || file.SizeBytes <= 0 ||
            file.MissingCompanions.Count > 0 || file.RuntimeTooOld ||
            (facts.MemoryBudgetBytes is long budget && file.SizeBytes > budget)) return false;
        var installed = new HashSet<string>(facts.InstalledFiles, StringComparer.OrdinalIgnoreCase);
        var evaluation = MediaSelectionEngine.Evaluate(MediaCatalogue.Shipped, family, variant, hardware,
            installed, _ => null, _ => true);
        return evaluation.Selectable && evaluation.Eligible;
    }

    // The UI's installed list intentionally deduplicates names. For an exact one-job
    // request, inspect the raw matching paths in both loader directories instead.
    internal static string? UniqueInstalledPath(string name, string expectedFolder, string otherFolder)
    {
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(name)) return null;
        string? found = null;
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };
        foreach ((string folder, bool expected) in new[] { (expectedFolder, true), (otherFolder, false) })
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles(folder, name, options))
                {
                    if (!string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!expected || found is not null
                        || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
                    found = path;
                }
            }
            catch (DirectoryNotFoundException) when (!expected) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        return found;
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
            if (!family.IsSupported || variant.Lane != "standard" || family.RegistryFamily is null
                || !variant.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
                || !facts.InstalledFiles.Contains(variant.FileName, StringComparer.OrdinalIgnoreCase)) continue;
            RegistryFamily? registry = MediaCompanionRegistry.Shipped.FindFamily(family.RegistryFamily);
            if (registry is not { IsSupported: true, MainLoader: { } loader } || !registry.Pipelines.Contains(type, StringComparer.Ordinal)
                || registry.TemplateFor(type) is not string template) continue;
            string expectedFolder = LocalAiPaths.MainModelFolderPath(loader.Folder);
            string otherFolder = loader.Folder == "checkpoints" ? LocalAiPaths.DiffusionModelsPath : LocalAiPaths.CheckpointsPath;
            string? verifiedPath = UniqueInstalledPath(variant.FileName, expectedFolder, otherFolder);
            if (verifiedPath is null) continue;
            string file = Path.GetFileName(verifiedPath);
            if (!string.Equals(verifiedPath, LocalAiPaths.MainModelPath(file), StringComparison.OrdinalIgnoreCase)
                || !EligibleVariant(family, variant, facts, hardware, capability, file)) continue;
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

    // Explicit inspection only: look up the shipped Standard registry template associated with this
    // installed file name, not the current lane, detected model family, or effective dispatch graph.
    internal static MediaCheckpointEffective? FindRegisteredTemplateForInspection(LocalAiPaths.InitializedRoot root, string type, string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (type is not ("image" or "edit")) return null;
        var candidates = MediaCatalogue.Shipped.VariantsFor(Capability(type)).Where(candidate =>
            candidate.Family.IsSupported && candidate.Variant.Lane == "standard" &&
            string.Equals(candidate.Variant.FileName, file, StringComparison.Ordinal)).Take(2).ToArray();
        if (candidates.Length != 1) return null;
        var (family, _) = candidates[0];
        if (family.RegistryFamily is not { } registryId ||
            MediaCompanionRegistry.Shipped.FindFamily(registryId) is not { IsSupported: true, MainLoader: { } loader } registry ||
            !registry.Pipelines.Contains(type, StringComparer.Ordinal) || registry.TemplateFor(type) is not { } template || Path.GetFileName(template) != template)
            return null;
        if (loader.Folder is not ("checkpoints" or "diffusion_models")) return null;
        string folder = LocalAiPaths.ComfyModelFolderUnder(root.Path, loader.Folder);
        string other = LocalAiPaths.ComfyModelFolderUnder(root.Path,
            loader.Folder == "checkpoints" ? "diffusion_models" : "checkpoints");
        if (!InstalledMediaTemplateInspection.HasOrdinaryDirectoryChain(folder,
                GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory, ct: ct) ||
            !InstalledMediaTemplateInspection.HasOrdinaryDirectoryChain(other,
                GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory, allowMissingLeaf: true, ct: ct)) return null;
        string? found = InstalledMediaTemplateInspection.FindExactCheckpoint(file,
            () => Directory.EnumerateFileSystemEntries(folder), () => Directory.EnumerateFileSystemEntries(other),
            path => GuidedMediaCheckpointIdentity.IsOrdinaryLocalFile(path) && new FileInfo(path).Length > 0, ct);
        if (found is null) return null;
        return new(type, template, file, true, [loader.ClassType + "." + loader.Input], null,
            FamilyId: registry.Id, LoaderNode: loader.Node, LoaderClass: loader.ClassType, LoaderInput: loader.Input);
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
