using System.Collections.Frozen;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

/// <summary>A bounded one-burst hint; only already admitted paths can use it to bypass the metadata fast skip.</summary>
internal sealed class WatchedFolderFileHints(
    WatchedFolderFileHints.Binding binding, IEnumerable<string> paths,
    Func<Func<WatchedFolderStart>, WatchedFolderStart> withCurrentBurst)
{
    internal const int MaximumPaths = 64;
    internal sealed record Binding(string SourceId, string Folder, string Registration, long ResetGeneration);
    private readonly FrozenSet<string> _paths = paths.Take(MaximumPaths).ToFrozenSet(StringComparer.Ordinal);

    internal bool MatchesSelection(string sourceId, string folder, string registration) =>
        sourceId == binding.SourceId && registration == binding.Registration && Normalize(folder) == binding.Folder;

    internal WatchedFolderStart Admit(string sourceId, string folder, string registration, long resetGeneration,
        Func<IReadOnlySet<string>?, WatchedFolderStart> queue) =>
        MatchesSelection(sourceId, folder, registration)
            // A whole-store reset can leave the very same registration. Keep
            // the established scan then, but retire all optional byte hints;
            // a new scoped watch captures the new reset generation.
            ? withCurrentBurst(() => queue(resetGeneration == binding.ResetGeneration ? _paths : null))
            : WatchedFolderStart.Rejected;

    internal static Binding? Capture(RagStore store, RagSourceDto source)
    {
        try
        {
            return store.WithIndexFolderRegistration<Binding>(source.Id, (folder, registration, reset) =>
                folder == source.FolderPath && Normalize(folder) is { } exactFolder
                && registration == ReviewedDocumentSearchScope.Fingerprint(source.Id, folder, source.AddedUtc)
                    ? new(source.Id, exactFolder, registration, reset) : null, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { return null; } // The established metadata-only watcher path remains available.
    }

    internal static string? Normalize(string path)
    {
        if (path.Length is 0 or > 1024 || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    internal static string? ExactDescendant(string folder, string reported)
    {
        if (Normalize(reported) != reported || reported.Length <= folder.Length) return null;
        string parent = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return reported.StartsWith(parent, StringComparison.Ordinal) ? reported : null;
    }
}
