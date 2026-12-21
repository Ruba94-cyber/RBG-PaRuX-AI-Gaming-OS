using System.Text.Json;

namespace PaRuX.Server;

// Shared saved-output selection for live jobs and restart recovery. ComfyUI may report a PreviewImage
// beside a saved output; only the latter is safe to collect as a completed media artifact.
internal static class ComfySavedOutputValidator
{
    private static readonly string[] MediaCollections = { "images", "gifs", "videos" };

    internal const int OwnedVideoHistoryMaxBytes = 1024 * 1024;
    internal enum HistoryState { Pending, Failed, Complete }
    internal readonly record struct OwnedVideoHistory(HistoryState State, string? Filename = null, string? Subfolder = null);

    // This parser recognises reported state only. It does not attest the history
    // transport, and it never resolves, opens or owns the returned path.
    internal static OwnedVideoHistory ReadOwnedVideoHistory(ReadOnlyMemory<byte> bytes, string promptId, string saveNode)
    {
        if (bytes.Length is 0 or > OwnedVideoHistoryMaxBytes) return default;
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            if (!TryUnique(document.RootElement, promptId, out JsonElement entry)
                || !TryUnique(entry, "status", out JsonElement status)
                || !TryUnique(status, "status_str", out JsonElement state) || state.ValueKind != JsonValueKind.String
                || !TryUnique(status, "completed", out JsonElement completed)) return default;
            if (state.ValueEquals("error") && completed.ValueKind == JsonValueKind.False)
                return new(HistoryState.Failed);
            if (!state.ValueEquals("success") || completed.ValueKind != JsonValueKind.True
                || !TryUnique(entry, "outputs", out JsonElement outputs)
                || !TryUnique(outputs, saveNode, out JsonElement node) || node.ValueKind != JsonValueKind.Object)
                return default;

            string? filename = null, subfolder = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in node.EnumerateObject())
            {
                if (!MediaCollections.Contains(property.Name, StringComparer.Ordinal)) continue;
                if (!seen.Add(property.Name) || property.Value.ValueKind != JsonValueKind.Array) return default;
                foreach (JsonElement asset in property.Value.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object || !TryUnique(asset, "type", out JsonElement kind)
                        || kind.ValueKind != JsonValueKind.String) return default;
                    if (kind.ValueEquals("temp") || kind.ValueEquals("input")) continue;
                    if (!kind.ValueEquals("output") || filename != null
                        || !TryUnique(asset, "filename", out JsonElement leaf) || leaf.ValueKind != JsonValueKind.String
                        || !TryUnique(asset, "subfolder", out JsonElement folder) || folder.ValueKind != JsonValueKind.String)
                        return default;
                    filename = leaf.GetString();
                    subfolder = folder.GetString();
                    if (string.IsNullOrWhiteSpace(filename) || filename.Length > 1024 || subfolder is null || subfolder.Length > 4096
                        || filename.Any(char.IsControl) || subfolder.Any(char.IsControl)) return default;
                }
            }
            return filename is null ? default : new(HistoryState.Complete, filename, subfolder);
        }
        catch (JsonException) { return default; }
    }

    private static bool TryUnique(JsonElement owner, string key, out JsonElement value)
    {
        value = default;
        if (owner.ValueKind != JsonValueKind.Object) return false;
        bool found = false;
        foreach (JsonProperty property in owner.EnumerateObject())
        {
            if (!property.NameEquals(key)) continue;
            if (found) return false;
            found = true;
            value = property.Value;
        }
        return found;
    }

    internal static async Task<OwnedVideoHistory> ObserveOwnedVideoHistoryAsync(HttpClient http, string url,
        string promptId, string saveNode, TimeSpan budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (budget <= TimeSpan.Zero) return default;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(budget);
        try
        {
            using HttpResponseMessage response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, bound.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > OwnedVideoHistoryMaxBytes)
                return default;
            using Stream stream = await response.Content.ReadAsStreamAsync(bound.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            while (true)
            {
                int available = OwnedVideoHistoryMaxBytes + 1 - (int)buffer.Length;
                int received = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, available)), bound.Token)
                    .ConfigureAwait(false);
                if (received == 0) break;
                if (received >= available) return default;
                buffer.Write(chunk, 0, received);
            }
            bound.Token.ThrowIfCancellationRequested();
            if (response.Content.Headers.ContentLength is long declared && declared != buffer.Length) return default;
            return ReadOwnedVideoHistory(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), promptId, saveNode);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return default; // This single existing poll could not confirm any terminal outcome.
        }
    }

    internal static bool TryFirstSavedMedia(JsonElement saveOutput, out JsonElement asset)
    {
        foreach (string collectionName in MediaCollections)
        {
            if (!saveOutput.TryGetProperty(collectionName, out JsonElement media) || media.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement item in media.EnumerateArray())
            {
                string? kind = item.TryGetProperty("type", out JsonElement type) ? type.GetString() : null;
                if (!IsSavedOutputType(kind)) continue;
                if (!item.TryGetProperty("filename", out JsonElement filename) || string.IsNullOrWhiteSpace(filename.GetString())) continue;
                asset = item;
                return true;
            }
        }
        asset = default;
        return false;
    }

    internal static string? FindSavedMediaPath(JsonElement outputs, string outputRoot, string? saveNodeId)
    {
        if (outputs.ValueKind != JsonValueKind.Object) return null;
        if (!string.IsNullOrWhiteSpace(saveNodeId))
        {
            if (!outputs.TryGetProperty(saveNodeId, out JsonElement selectedNode)) return null;
            return SavedPathForNode(selectedNode, outputRoot);
        }

        foreach (JsonProperty node in outputs.EnumerateObject())
        {
            string? path = SavedPathForNode(node.Value, outputRoot);
            if (path != null) return path;
        }
        return null;
    }

    private static string? SavedPathForNode(JsonElement node, string outputRoot)
    {
        if (!TryFirstSavedMedia(node, out JsonElement asset)) return null;
        string fileName = asset.GetProperty("filename").GetString()!;
        string subfolder = asset.TryGetProperty("subfolder", out JsonElement sub) ? sub.GetString() ?? string.Empty : string.Empty;
        try { return ResolvePath(fileName, subfolder, outputRoot); }
        catch (InvalidDataException) { return null; }
    }

    internal static string ResolvePath(string fileName, string subfolder, string outputRoot)
    {
        // ComfyUI may report either separator regardless of the host running Core.
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ||
            fileName.IndexOfAny(['/', '\\', ':']) >= 0 || fileName != Path.GetFileName(fileName))
            throw new InvalidDataException("The saved media filename is invalid.");

        string root = Path.GetFullPath(outputRoot);
        string candidate;
        if (subfolder.Contains(':'))
            throw new InvalidDataException("The saved media subfolder is invalid.");
        try
        {
            string relativeFolder = subfolder.Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            candidate = Path.GetFullPath(Path.Combine(root, relativeFolder, fileName));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            throw new InvalidDataException("The saved media output path is invalid.", ex);
        }

        string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootPrefix, pathComparison))
            throw new InvalidDataException("The saved media output path is outside the ComfyUI output folder.");
        return candidate;
    }

    private static bool IsSavedOutputType(string? kind) => kind == null || kind == "output";
}
