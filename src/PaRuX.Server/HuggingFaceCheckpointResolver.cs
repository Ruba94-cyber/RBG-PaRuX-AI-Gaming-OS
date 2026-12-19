using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Resolves "owner/name" plus a file path inside the repository into a pinned, sized checkpoint download. The client never
/// supplies a URL: PaRuX reads the repository listing from huggingface.co itself, requires the file to be listed there,
/// takes the LFS size, SHA-256 and commit from the listing and builds the resolve URL. The result is then posted to the normal download
/// endpoint, whose own validation and (after the transfer) media family gate still apply.
/// </summary>
public sealed class HuggingFaceCheckpointResolver
{
    private const int MaximumListingBytes = 6 * 1024 * 1024;
    private readonly HttpClient _http;

    public HuggingFaceCheckpointResolver(HttpClient http) => _http = http;

    public async Task<HuggingFaceCheckpointResolution> ResolveAsync(string repoId, string filePath, CancellationToken ct)
    {
        (string safeRepo, string safePath) = ValidateInputs(repoId, filePath);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://huggingface.co/api/models/" + safeRepo + "?blobs=true");
        request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_http.Timeout != Timeout.InfiniteTimeSpan) budget.CancelAfter(_http.Timeout);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
            .ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidDataException("Hugging Face has no public repository named \"" + safeRepo + "\".");
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException("Hugging Face answered " + (int)response.StatusCode + " for \"" + safeRepo + "\"; try again later.");
        if (response.Content.Headers.ContentLength is > MaximumListingBytes)
            throw new InvalidDataException("The publisher listing exceeds PaRuX's metadata limit.");
        await using Stream input = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
        using var contents = new MemoryStream();
        byte[] chunk = new byte[32 * 1024];
        while (true)
        {
            int read = await input.ReadAsync(chunk.AsMemory(), budget.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (contents.Length > MaximumListingBytes - read)
                throw new InvalidDataException("The publisher listing exceeds PaRuX's metadata limit.");
            contents.Write(chunk, 0, read);
        }
        budget.Token.ThrowIfCancellationRequested();
        return BuildResolution(safeRepo, safePath, Encoding.UTF8.GetString(contents.GetBuffer(), 0, (int)contents.Length));
    }

    /// <summary>Strict shape check on what the user typed. Returns the normalised repo id and file path.</summary>
    public static (string RepoId, string FilePath) ValidateInputs(string? repoId, string? filePath)
    {
        string[] parts = (repoId ?? string.Empty).Trim().Split('/');
        if (parts.Length != 2 || parts.Any(p => !IsSafeRepoPart(p)))
            throw new InvalidDataException("Repository must look like owner/name (letters, digits, - _ . only).");

        string path = (filePath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        if (path.Length == 0 || path.Length > 400)
            throw new InvalidDataException("Enter the path of a .safetensors or .gguf file inside the repository.");
        string[] segments = path.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || !segment.All(IsSafePathChar))
                throw new InvalidDataException("The file path may only contain letters, digits, - _ . + ( ) and / and no \"..\" segments.");
        }
        bool gguf = path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
        if (!path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) && !gguf)
            throw new InvalidDataException("Only .safetensors or .gguf checkpoints can be added here.");
        // A GGUF media file is only worth downloading once PaRuX's ComfyUI-GGUF node is installed and verified.
        if (gguf && !ComfyGgufNodeService.VerifiedForGates())
            throw new InvalidDataException(MediaCheckpointResolution.GgufUnavailableMessage);
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(segments[^1]))
            throw new InvalidDataException("The file name is not a valid managed model file name.");
        return (parts[0] + "/" + parts[1], path);
    }

    /// <summary>Pure: turns a Hugging Face model-detail document (blobs=true) into the resolution, or refuses.</summary>
    public static HuggingFaceCheckpointResolution BuildResolution(string repoId, string filePath, string detailJson)
    {
        HfDetail? detail;
        try
        {
            using JsonDocument document = JsonDocument.Parse(detailJson,
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            detail = document.RootElement.Deserialize<HfDetail>();
        }
        catch (JsonException) { throw new InvalidDataException("Hugging Face returned a listing PaRuX could not read."); }

        string? revision = ModelRevisionIdentity.Normalize(detail?.Sha);
        if (detail == null || revision == null)
            throw new InvalidDataException("The repository did not report an immutable commit, so the download cannot be pinned.");

        if (!string.Equals(detail.Id, repoId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The publisher listing belongs to a different repository.");
        HfFile[] files = detail.Siblings?.Where(s => s != null && string.Equals(s.RFilename, filePath, StringComparison.Ordinal))
            .Take(2).ToArray() ?? Array.Empty<HfFile>();
        if (files.Length == 0)
            throw new InvalidDataException("\"" + filePath + "\" is not listed in " + repoId + " at the current commit. Check the exact path.");
        if (files.Length != 1)
            throw new InvalidDataException("The current publisher listing contains ambiguous file entries.");
        HfLfs? lfs = files[0].Lfs;
        if (lfs?.Size is not > 0 || !VerifiedDownload.IsValidSha256(lfs.Sha256))
            throw new InvalidDataException("The current publisher listing did not provide both an exact LFS size and SHA-256. No download can start.");
        long size = lfs.Size.Value;
        // A selected file with inconsistent publisher claims is not one
        // exact reviewed artifact. Omitted/null redundant fields remain valid.
        if (files[0].Size.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                && (files[0].Size.ValueKind != JsonValueKind.Number
                    || !files[0].Size.TryGetInt64(out long listedSize) || listedSize != size)
            || lfs.Oid.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                && (lfs.Oid.ValueKind != JsonValueKind.String
                    || !string.Equals(lfs.Oid.GetString(), lfs.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The selected checkpoint listing reports contradictory size or digest claims. No download can start.");

        string fileName = filePath[(filePath.LastIndexOf('/') + 1)..];
        string url = "https://huggingface.co/" + repoId + "/resolve/" + revision + "/"
            + string.Join('/', filePath.Split('/').Select(Uri.EscapeDataString));
        return new HuggingFaceCheckpointResolution
        {
            RepoId = repoId, Revision = revision, FilePath = filePath, FileName = fileName,
            SizeBytes = size, Sha256 = lfs.Sha256!.ToLowerInvariant(), DownloadUrl = url, License = ReadLicense(detail)
        };
    }

    private static string? ReadLicense(HfDetail detail)
    {
        JsonElement license = detail.CardData?.License ?? default;
        return license.ValueKind == JsonValueKind.Undefined ? null : DatasetDownloadService.NormalizeLicense(license);
    }

    private static bool IsSafeRepoPart(string part) =>
        part.Length is > 0 and <= 100 && part is not "." and not ".."
        && part.All(c => (c < 128 && char.IsLetterOrDigit(c)) || c is '-' or '_' or '.');

    private static bool IsSafePathChar(char c) =>
        (c < 128 && char.IsLetterOrDigit(c)) || c is '-' or '_' or '.' or '+' or '(' or ')';

    private sealed class HfDetail
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("sha")] public string? Sha { get; set; }
        [JsonPropertyName("siblings")] public List<HfFile>? Siblings { get; set; }
        [JsonPropertyName("cardData")] public HfCard? CardData { get; set; }
    }

    private sealed class HfFile
    {
        [JsonPropertyName("rfilename")] public string RFilename { get; set; } = string.Empty;
        [JsonPropertyName("size")] public JsonElement Size { get; set; }
        [JsonPropertyName("lfs")] public HfLfs? Lfs { get; set; }
    }

    private sealed class HfLfs
    {
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        [JsonPropertyName("oid")] public JsonElement Oid { get; set; }
    }

    private sealed class HfCard { [JsonPropertyName("license")] public JsonElement License { get; set; } }
}
