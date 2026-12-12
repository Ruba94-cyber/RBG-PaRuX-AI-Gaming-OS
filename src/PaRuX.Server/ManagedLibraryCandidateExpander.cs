using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Expands an ordinary role candidate list with eligible top-level GGUFs in PaRuX's Managed
/// Model Library for interactive AUTO routing. File names can rule out a known incompatible
/// modality or lane, but they do not prove a file's contents, license, or hardware fit.
/// </summary>
public static class ManagedLibraryCandidateExpander
{
    public static List<string> Expand(
        IReadOnlyList<string> registeredCandidates,
        string managedModelsDirectory,
        bool uncensoredRole = false)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfUsable(string? path, bool managedLibraryEntry)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            if (!string.Equals(Path.GetExtension(path), ".gguf", StringComparison.OrdinalIgnoreCase)) return;
            if (managedLibraryEntry)
            {
                string fileName = Path.GetFileName(path);
                if (!IsLikelyBaseTextModelFileName(fileName)) return;
                bool declaredUncensored = ModelLaneClassifier.Assign(null, fileName, tags: null).Lane
                    == ModelLaneClassifier.Uncensored;
                // Do not infer a different lane for an unregistered library entry.
                // Existing explicit role registrations retain their separate behavior.
                if (uncensoredRole != declaredUncensored) return;
            }

            string full;
            try { full = Path.GetFullPath(path); }
            catch { return; }
            if (seen.Add(full)) result.Add(full);
        }

        foreach (string path in registeredCandidates) AddIfUsable(path, managedLibraryEntry: false);

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedModelsDirectory));
            FileAttributes rootAttributes = File.GetAttributes(root);
            if ((rootAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return result;

            // Resolve the complete case-insensitive name inventory before admitting any
            // implicit entries. Otherwise the first directory entry wins on a case-sensitive
            // volume even though the router subsequently treats both as the same name.
            var entries = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = 0,
                IgnoreInaccessible = false
            };
            foreach (string path in Directory.EnumerateFiles(root, "*.gguf", options))
            {
                if (!string.Equals(Path.GetExtension(path), ".gguf", StringComparison.OrdinalIgnoreCase)) continue;
                string fileName = Path.GetFileName(path);
                if (!entries.TryAdd(fileName, path)) entries[fileName] = null;
            }

            foreach (string? path in entries.Values)
            {
                if (path is null) continue;
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                AddIfUsable(path, managedLibraryEntry: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        return result;
    }

    /// <summary>
    /// Known projector and non-text GGUF names are inadmissible for automatic text routing.
    /// The runtime still validates the underlying file even when its name is unremarkable.
    /// </summary>
    public static bool IsLikelyBaseTextModelFileName(string? fileName)
    {
        string name = (fileName ?? string.Empty).Trim();
        if (name.Length == 0) return false;
        if (GgufFileNaming.IsProjector(name) || name.Contains("projector", StringComparison.OrdinalIgnoreCase))
            return false;
        return ModelCategoryClassifier.Classify(string.Empty, [name], tags: null) is not
            (ModelCategoryClassifier.Embedding or ModelCategoryClassifier.Reranker or
             ModelCategoryClassifier.Image or ModelCategoryClassifier.ImageEdit or ModelCategoryClassifier.Video
             or ModelCategoryClassifier.SpeechStt or ModelCategoryClassifier.SpeechTts or ModelCategoryClassifier.Music
             or ModelCategoryClassifier.Audio);
    }
}
