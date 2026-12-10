namespace PaRuX.Contracts;

/// <summary>Read-only admission for a complete local dataset preview, never a portable path fallback.</summary>
public static class LocalExactDatasetRead
{
    public const int MaximumSnapshotBytes = 32 * 1024 * 1024;

    public static bool IsSupportedPathShape(string? path) =>
        LocalDepthPackStorage.IsExactJsonLinesDatasetPath(path);

    public static Task<byte[]> SnapshotAsync(string path, CancellationToken ct) =>
        Task.Run(() => LocalDepthPackStorage.ReadExactJsonLinesDataset(path, MaximumSnapshotBytes, ct), ct);
}
