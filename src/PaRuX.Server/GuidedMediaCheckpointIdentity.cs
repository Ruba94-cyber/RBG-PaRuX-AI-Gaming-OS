namespace PaRuX.Server;

/// <summary>One guided image/edit/video offer's admitted local loader. No ambient route or
/// file-name hint can substitute for the family of the verified Safetensors bytes.</summary>
internal sealed class GuidedMediaCheckpointIdentity
{
    private readonly MediaCompanionRegistry _registry;
    internal string FamilyId { get; }
    internal string FileName { get; }
    internal string Folder { get; }

    private GuidedMediaCheckpointIdentity(MediaCompanionRegistry registry, string familyId, string fileName, string folder) =>
        (_registry, FamilyId, FileName, Folder) = (registry, familyId, fileName, folder);

    internal static GuidedMediaCheckpointIdentity Require(string? familyId, string? name, string type, MediaCompanionRegistry registry)
    {
        if (type is not ("image" or "edit" or "video") || name is null ||
            !ModelDownloadProvenanceManifestStore.IsSafeFileName(name)
            || !name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            || familyId is null || registry.FindFamily(familyId) is not { IsSupported: true, MainLoader: { } loader } family
            || !family.Pipelines.Contains(type, StringComparer.Ordinal) || family.TemplateFor(type) is null
            || (loader.ClassType, loader.Folder) is not (("UNETLoader", "diffusion_models") or ("CheckpointLoaderSimple", "checkpoints")))
            throw new InvalidDataException("This reviewed checkpoint does not identify a supported guided loader.");
        return new(registry, family.Id, name, loader.Folder);
    }

    internal void RequireHeader(Stream pinnedFile) => ReadRequiredHeader(pinnedFile);

    internal MediaFamilyDetection ReadRequiredHeader(Stream pinnedFile)
    {
        MediaFamilyDetection actual = MediaFamilyDetector.Detect(SafetensorsHeaderReader.Read(pinnedFile), _registry);
        if (!string.Equals(actual.FamilyId, FamilyId, StringComparison.Ordinal) || actual.Support != "supported")
            throw new InvalidDataException("The verified checkpoint did not match the reviewed model family. No replacement was activated.");
        return actual;
    }

    internal void RequireUnambiguousLoaderPaths(string expectedFolder, string otherFolder, bool requireExisting)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            AttributesToSkip = 0,
            IgnoreInaccessible = false
        };
        bool found = false;
        foreach ((string folder, bool expected) in new[] { (expectedFolder, true), (otherFolder, false) })
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(folder);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & BlockedLocalAttributes) != 0)
                    throw new InvalidDataException("A loader folder is not an ordinary local directory.");
                foreach (string path in Directory.EnumerateFiles(folder, FileName, options))
                {
                    if (!string.Equals(Path.GetFileName(path), FileName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!expected || found || !string.Equals(Path.GetFileName(path), FileName, StringComparison.Ordinal)
                        || !IsOrdinaryLocalFile(path))
                        throw new InvalidDataException("The reviewed checkpoint name does not select exactly one ordinary file in the required loader folder.");
                    found = true;
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
        }
        if (requireExisting && !found)
            throw new InvalidDataException("The reviewed checkpoint is unavailable in its required loader folder.");
    }

    private const FileAttributes BlockedLocalAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline
        | FileAttributes.Device | (FileAttributes)0x00440000; // Recall-on-open / recall-on-data-access.

    internal static bool IsOrdinaryLocalDirectory(string path) =>
        (File.GetAttributes(path) & (BlockedLocalAttributes | FileAttributes.Directory)) == FileAttributes.Directory;

    internal static bool IsOrdinaryLocalFile(string path) =>
        (File.GetAttributes(path) & (BlockedLocalAttributes | FileAttributes.Directory)) == 0;
}
