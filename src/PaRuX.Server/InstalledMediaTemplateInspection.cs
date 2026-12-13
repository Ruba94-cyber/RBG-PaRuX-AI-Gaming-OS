using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class InstalledMediaTemplateInspection
{
    internal const int MaximumTemplateBytes = 256 * 1024;
    internal const int MaximumLoaderEntries = 1024; // No complete observation after a partial listing.

    internal static async Task<InstalledMediaTemplateObservation?> InspectAsync(string type, string file, CancellationToken ct)
    {
        if (type is not ("image" or "edit") ||
            !ModelDownloadProvenanceManifestStore.IsSafeFileName(file) ||
            !file.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var root = LocalAiPaths.ReadInitializedRoot();
            bool StillCurrent() => root is not null && ReferenceEquals(root, LocalAiPaths.ReadInitializedRoot())
                && !CorporateMode.IsActive;
            if (root is null || !StillCurrent() ||
                MediaJobModelSelection.FindRegisteredTemplateForInspection(root, type, file, ct) is not { } expected) return null;
            string template = Path.Combine(LocalAiPaths.ConfigDirUnder(root.Path), expected.TemplateFile);
            // Only a shipped registry leaf is read. Ordinary-path/attribute checks are point-in-time
            // and refuse known redirected or offline objects; they are not native hydration guarantees.
            if (!StillCurrent() || !OrdinaryTemplatePath(template, ct)) return null;
            ct.ThrowIfCancellationRequested();
            await using var stream = new FileStream(template, FileMode.Open, FileAccess.Read, FileShare.Read,
                8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!StillCurrent() || !OrdinaryTemplatePath(template, ct) || stream.Length is < 1 or > MaximumTemplateBytes) return null;
            byte[] data = new byte[MaximumTemplateBytes + 1];
            int count = await stream.ReadAtLeastAsync(data, data.Length, false, ct);
            if (!StillCurrent() || count > MaximumTemplateBytes || stream.Length != count ||
                !OrdinaryTemplatePath(template, ct) ||
                MediaJobModelSelection.FindRegisteredTemplateForInspection(root, type, file, ct) is not { } latest ||
                latest.TemplateFile != expected.TemplateFile || latest.FamilyId != expected.FamilyId ||
                latest.LoaderNode != expected.LoaderNode || latest.LoaderClass != expected.LoaderClass ||
                latest.LoaderInput != expected.LoaderInput || latest.File != expected.File) return null;
            ct.ThrowIfCancellationRequested();
            var observation = ReadTemplate(data.AsMemory(0, count), expected);
            return StillCurrent() ? observation : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool OrdinaryTemplatePath(string template, CancellationToken ct)
    {
        if (!HasOrdinaryDirectoryChain(Path.GetDirectoryName(template)!,
                GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory, ct: ct)) return false;
        ct.ThrowIfCancellationRequested();
        return GuidedMediaCheckpointIdentity.IsOrdinaryLocalFile(template);
    }

    // Testable order constraint: inspect each existing parent before touching a descendant.
    // These are point-in-time attributes, not held native directory handles.
    internal static bool HasOrdinaryDirectoryChain(string directory, Func<string, bool> observe, bool allowMissingLeaf = false,
        Func<string, bool>? isOrdinaryVolume = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(directory)) return false;
        var chain = new Stack<string>();
        for (DirectoryInfo? parent = new(directory); parent != null; parent = parent.Parent)
            chain.Push(parent.FullName);
        if (!(isOrdinaryVolume ?? IsOrdinaryVolume)(chain.Peek())) return false;
        while (chain.TryPop(out string? path))
        {
            ct.ThrowIfCancellationRequested();
            try { if (!observe(path)) return false; }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                return allowMissingLeaf && chain.Count == 0;
            }
        }
        return true;
    }

    private static bool IsOrdinaryVolume(string root) =>
        OperatingSystem.IsWindows() && root.Length == 3 && root[1] == ':' &&
            new DriveInfo(root).DriveType == DriveType.Fixed;

    internal static string? FindExactCheckpoint(string leaf, Func<IEnumerable<string>> expected,
        Func<IEnumerable<string>> alternate, Func<string, bool> hasOrdinaryPositiveLength, CancellationToken ct = default)
    {
        string? found = null;
        foreach (bool expectedFolder in new[] { true, false })
        {
            ct.ThrowIfCancellationRequested();
            int observed = 0;
            try
            {
                using var entries = (expectedFolder ? expected() : alternate()).GetEnumerator();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!entries.MoveNext()) break;
                    ct.ThrowIfCancellationRequested();
                    string path = entries.Current;
                    if (++observed > MaximumLoaderEntries) return null;
                    string candidate = Path.GetFileName(path);
                    if (!string.Equals(candidate, leaf, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!expectedFolder || found is not null || candidate != leaf) return null;
                    found = path;
                }
            }
            catch (DirectoryNotFoundException) when (!expectedFolder && observed == 0) { }
        }
        ct.ThrowIfCancellationRequested();
        // Never open the checkpoint. Even a matching positive size is only a presence check.
        return found is not null && hasOrdinaryPositiveLength(found) ? found : null;
    }

    internal static InstalledMediaTemplateObservation? ReadTemplate(ReadOnlyMemory<byte> bytes, MediaCheckpointEffective expected)
    {
        if (bytes.Length is < 1 or > MaximumTemplateBytes) return null;
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("prompt", out var graph) ||
            graph.ValueKind != JsonValueKind.Object || !graph.TryGetProperty(expected.LoaderNode, out var loader) ||
            loader.ValueKind != JsonValueKind.Object || !loader.TryGetProperty("class_type", out var kind) ||
            kind.ValueKind != JsonValueKind.String || kind.GetString() != expected.LoaderClass ||
            !loader.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Object ||
            !inputs.TryGetProperty(expected.LoaderInput, out var value) || value.ValueKind != JsonValueKind.String ||
            SubmittedMediaCheckpoint.ValidName(value.GetString()) is not { } literal ||
            !literal.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) return null;
        return new(expected.Type, expected.File, Convert.ToHexString(SHA256.HashData(bytes.Span)).ToLowerInvariant(), bytes.Length);
    }
}
