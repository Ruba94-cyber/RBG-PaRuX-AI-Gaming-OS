namespace PaRuX.Server.Tests;

/// <summary>Deterministic metadata for the exact same-length churn in the opt-in benchmark.
/// Epochs are past UTC whole minutes so coarse supported filesystems can represent both.</summary>
internal static class SemanticIndexBenchmarkChurn
{
    private const int Stride = 7;

    internal static readonly DateTime InitialWriteUtc = new(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime EditedWriteUtc = InitialWriteUtc.AddMinutes(2);

    internal static int CorpusIndex(int editOrdinal) => checked(editOrdinal * Stride);

    internal static bool Includes(int corpusIndex, int editCount) =>
        corpusIndex > 0 && corpusIndex % Stride == 0 && corpusIndex / Stride <= editCount;

    internal static void RecordInitialEpoch(string path) => ApplyEpoch(path, InitialWriteUtc);

    internal static void RewritePreservingLength(string path, Action rewrite)
    {
        var before = new FileInfo(path);
        if (!before.Exists || before.Length <= 0 || before.LastWriteTimeUtc != InitialWriteUtc)
            throw new InvalidDataException("A benchmark edit did not start from the prepared source epoch.");
        long originalLength = before.Length;
        rewrite();
        FileInfo edited = ApplyEpoch(path, EditedWriteUtc);
        if (edited.Length != originalLength)
            throw new InvalidDataException("A benchmark edit changed the source length.");
    }

    private static FileInfo ApplyEpoch(string path, DateTime timestamp)
    {
        File.SetLastWriteTimeUtc(path, timestamp);
        var observed = new FileInfo(path);
        if (!observed.Exists || observed.LastWriteTimeUtc != timestamp)
            throw new InvalidDataException("The benchmark workspace cannot represent its required source epochs.");
        return observed;
    }
}
