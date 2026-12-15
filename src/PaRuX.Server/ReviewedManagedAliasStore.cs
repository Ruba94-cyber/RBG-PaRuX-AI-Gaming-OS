using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Caller owns the shared model-library alias lock. No model bytes are read or renamed.</summary>
internal static class ReviewedManagedAliasStore
{
    private const int MaximumAliasMapBytes = 1024 * 1024;
    private const FileAttributes NotLocalFile = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;
    private sealed record Stamp(long Size, DateTime LastWriteUtc);

    internal static ManagedModelAliasReceipt Apply(string directory, ManagedModelAliasReview review, CancellationToken ct)
    {
        if (!PaRuXPathSafety.IsSimpleFileName(review.FileName)
            || !review.FileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            || review.FileName.Any(ch => ch is '*' or '?')
            || GgufFileNaming.TryParseSplitPart(review.FileName, out _)
            || review.SizeBytes <= 0 || review.LastWriteUtc.Kind != DateTimeKind.Utc
            || !ManagedModelAliasText.TryNormalize(review.Alias, out string? normalized))
            throw new InvalidDataException("Invalid reviewed model alias.");

        if (CorporateModelImportPolicy.GetApprovedLocalPath(directory) is not { } localDirectory)
            throw new ReviewedLocalChatModelChangedException();
        using FileStream held = ChatRoutingPreferenceStore.OpenMatchingReviewedFile(
            new(review.FileName, review.SizeBytes, review.LastWriteUtc), localDirectory, ct);
        string sidecar = Path.Combine(localDirectory, ".aliases.json");
        Stamp? before = ObserveSidecar(sidecar);
        Dictionary<string, string> aliases = before is null ? new(StringComparer.Ordinal) : ReadAliases(sidecar, before);
        if (aliases.Keys.Any(name => name != review.FileName
                && string.Equals(name, review.FileName, StringComparison.OrdinalIgnoreCase))
            || aliases.GetValueOrDefault(review.FileName) != review.PreviousAlias)
            throw new ReviewedLocalChatModelChangedException();

        if (normalized != review.PreviousAlias)
        {
            if (normalized is null) aliases.Remove(review.FileName);
            else aliases[review.FileName] = normalized;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(aliases);
            if (bytes.Length > MaximumAliasMapBytes) throw new InvalidDataException("Model alias map is too large.");
            string stage = Path.Combine(localDirectory, ".alias-review-" + Guid.NewGuid().ToString("N") + ".partial");
            bool ownsStage = false;
            try
            {
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsStage = true;
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                ct.ThrowIfCancellationRequested();
                if (CorporatePackagePathObservation.InspectDirectoryChain(localDirectory) != DirectoryObservation.Ordinary
                    || ObserveSidecar(sidecar) != before)
                    throw new ReviewedLocalChatModelChangedException();
                File.Move(stage, sidecar, overwrite: before is not null);
            }
            finally
            {
                try
                {
                    if (ownsStage && CorporatePackagePathObservation.InspectDirectoryChain(localDirectory) == DirectoryObservation.Ordinary)
                        File.Delete(stage);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        return new(review.FileName, review.SizeBytes, review.LastWriteUtc, normalized);
    }

    private static Stamp? ObserveSidecar(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & NotLocalFile) != 0) throw new InvalidDataException("Model alias map is not an ordinary local file.");
            var info = new FileInfo(path);
            if (info.Length > MaximumAliasMapBytes) throw new InvalidDataException("Model alias map is too large.");
            return new(info.Length, info.LastWriteTimeUtc);
        }
        catch (FileNotFoundException) { return null; }
    }

    private static Dictionary<string, string> ReadAliases(string path, Stamp expected)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != expected.Size || ObserveSidecar(path) != expected)
            throw new ReviewedLocalChatModelChangedException();
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (document.RootElement.ValueKind != JsonValueKind.Object || ObserveSidecar(path) != expected)
            throw new InvalidDataException("Model alias map could not be confirmed.");
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Model alias map contains malformed entries.");
            aliases.Add(property.Name, property.Value.GetString()!);
        }
        return aliases;
    }
}
