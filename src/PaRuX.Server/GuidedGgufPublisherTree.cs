using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Reads one immutable public publisher tree for a reviewed guided download.</summary>
internal static class GuidedGgufPublisherTree
{
    private const int PageLimit = 1000;
    private const int MaxPages = 3;
    private const int MaxPageBytes = 4 * 1024 * 1024;
    private const string Query = "?recursive=true&limit=1000";
    private const string Failure = "The complete verified publisher tree is unavailable. Nothing was downloaded.";

    internal static async Task<ModelDownloadPlan> VerifyAsync(HttpClient client, ModelDownloadPlan reviewed,
        CancellationToken ct, Func<Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>? start = null,
        bool requireExactSplitLayout = false)
    {
        if (client.DefaultRequestHeaders.Authorization is not null
            || !ModelDiscoveryIdentity.IsSafeRepoId(reviewed.RepoId)
            || ModelRevisionIdentity.Normalize(reviewed.Revision) is not { } revision
            || !reviewed.Complete || reviewed.TextWeightsOnly && reviewed.Projector is not null || Pins(reviewed).Any(pin => pin.Item2 <= 0 || pin.Item3 is null))
            throw new InvalidDataException(Failure);
        Uri route = new($"https://huggingface.co/api/models/{reviewed.RepoId}/tree/{revision}");
        Uri requestUri = new(route.AbsoluteUri + Query);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<GgufSplitSetGrouper.Entry>();
        try
        {
            for (int page = 0; page < MaxPages; page++)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (!visited.Add(requestUri.AbsoluteUri)) throw new InvalidDataException(Failure);
                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
                request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
                Task<HttpResponseMessage> Send() => client.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, budget.Token);
                using HttpResponseMessage response = await (start is null ? Send() : start(Send)).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK
                    || response.RequestMessage?.RequestUri is { } final && final != requestUri
                    || response.Content.Headers.ContentLength > MaxPageBytes
                    || requireExactSplitLayout && (response.Headers.NonValidated.Contains("Content-Range")
                        || response.Content.Headers.NonValidated.Contains("Content-Range")))
                    throw new InvalidDataException(Failure);
                await using Stream input = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
                using var bounded = new BoundedReadStream(input, MaxPageBytes);
                using JsonDocument document = await JsonDocument.ParseAsync(bounded,
                    new JsonDocumentOptions { MaxDepth = 16 }, budget.Token).ConfigureAwait(false);
                if (requireExactSplitLayout && response.Content.Headers.ContentLength is { } length && length != bounded.BytesRead)
                    throw new InvalidDataException(Failure);
                AppendPage(document.RootElement, paths, files, budget.Token);
                int rows = document.RootElement.GetArrayLength();
                Uri? next = Next(response, route, requestUri);
                // The public API's maximum page cannot establish an exact terminal
                // count without a continuation: a discarded Link would look identical.
                if (rows == PageLimit && next is null || rows == 0 && (page != 0 || next is not null))
                    throw new InvalidDataException(Failure);
                if (next is null)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (requireExactSplitLayout && files.Any(file =>
                        GgufFileNaming.TryParseSplitPart(file.Path, out var part)
                        && part.Total != reviewed.PartCount
                        && string.Equals(part.SetKey, reviewed.SetName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(file.Path[..Math.Max(0, file.Path.LastIndexOf('/'))], reviewed.Directory, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException(Failure);
                    ModelDownloadPlan verified = ModelDownloadPlanner.Plan(reviewed.RepoId, revision, files,
                        reviewed.Quantization, setName: reviewed.SetName, directory: reviewed.Directory,
                        partCount: reviewed.PartCount, textWeightsOnly: reviewed.TextWeightsOnly);
                    if (!verified.Complete || verified.TextWeightsOnly != reviewed.TextWeightsOnly
                        || !Pins(verified).SequenceEqual(Pins(reviewed)))
                        throw new InvalidDataException("The publisher tree does not match the reviewed file set. Nothing was downloaded.");
                    return verified;
                }
                requestUri = next;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException(Failure);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(Failure);
        }
        throw new InvalidDataException(Failure);
    }

    private static IEnumerable<(string, long, string?)> Pins(ModelDownloadPlan plan) =>
        plan.Parts.Concat(plan.Projector is null ? [] : new[] { plan.Projector })
            .OrderBy(file => file.RepoFilePath, StringComparer.Ordinal)
            .Select(file => (file.RepoFilePath, file.SizeBytes, ModelDiscoveryIdentity.NormalizeSha256(file.Sha256)));

    private static void AppendPage(JsonElement tree, HashSet<string> paths,
        List<GgufSplitSetGrouper.Entry> files, CancellationToken ct)
    {
        if (tree.ValueKind != JsonValueKind.Array || tree.GetArrayLength() > PageLimit)
            throw new InvalidDataException(Failure);
        foreach (JsonElement row in tree.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!UniqueCanonical(row, ["path", "type", "size", "lfs"]) || Text(row, "path") is not { } path
                || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path) || !paths.Add(path))
                throw new InvalidDataException(Failure);
            string? type = Text(row, "type");
            if (type == "directory") continue;
            if (type != "file") throw new InvalidDataException(Failure);
            if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
            if (!row.TryGetProperty("size", out JsonElement size) || !Positive(size, out long listed))
                throw new InvalidDataException(Failure);
            if (!row.TryGetProperty("lfs", out JsonElement lfs) || lfs.ValueKind == JsonValueKind.Null)
            {
                // A Git blob can affect the complete inventory, but is not a verified LFS pin.
                files.Add(new GgufSplitSetGrouper.Entry(path, listed, null));
                continue;
            }
            if (!UniqueCanonical(lfs, ["size", "sha256", "oid"]) || !lfs.TryGetProperty("size", out JsonElement lfsSize)
                || !Positive(lfsSize, out long authoritative) || authoritative != listed)
                throw new InvalidDataException(Failure);
            string? sha = Digest(lfs, "sha256"), oid = Digest(lfs, "oid");
            if (sha is null && oid is null || sha is not null && oid is not null && sha != oid)
                throw new InvalidDataException(Failure);
            files.Add(new GgufSplitSetGrouper.Entry(path, listed, sha ?? oid));
        }
    }

    private static Uri? Next(HttpResponseMessage response, Uri route, Uri current)
    {
        if (!response.Headers.TryGetValues("Link", out IEnumerable<string>? headers)) return null;
        Uri? result = null;
        int count = 0;
        foreach (string line in headers)
        foreach (string link in line.Split(','))
        {
            if (++count > 8 || link.Length > 3000) throw new InvalidDataException(Failure);
            Match match = LinkValue.Match(link);
            if (!match.Success) throw new InvalidDataException(Failure);
            string relation = match.Groups["rel"].Value.ToLowerInvariant();
            if (relation is "first" or "prev") continue;
            if (relation != "next") throw new InvalidDataException(Failure);
            if (result != null || !Uri.TryCreate(current, match.Groups["url"].Value, out Uri? next)
                || next.Scheme != Uri.UriSchemeHttps || next.Host != "huggingface.co" || !next.IsDefaultPort
                || next.UserInfo.Length != 0 || next.Fragment.Length != 0 || next.AbsolutePath != route.AbsolutePath)
                throw new InvalidDataException(Failure);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string part in next.Query.TrimStart('?').Split('&'))
            {
                int equals = part.IndexOf('=');
                if (equals <= 0 || !parameters.TryAdd(part[..equals], Uri.UnescapeDataString(part[(equals + 1)..])))
                    throw new InvalidDataException(Failure);
            }
            if (!parameters.Remove("cursor", out string? cursor) || !Cursor.IsMatch(cursor)
                || parameters.Remove("recursive", out string? recursive) && recursive != "true"
                || parameters.Remove("limit", out string? limit) && limit != "1000"
                || parameters.Remove("expand", out string? expand) && expand != "false"
                || parameters.Count != 0)
                throw new InvalidDataException(Failure);
            result = new Uri(route.AbsoluteUri + Query + "&cursor=" + Uri.EscapeDataString(cursor));
        }
        return result;
    }

    private static bool UniqueCanonical(JsonElement element, ReadOnlySpan<string> pinFields)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string name = property.Name;
            if (!seen.Add(name)) return false;
            foreach (string pinField in pinFields)
                if (name != pinField && string.Equals(name, pinField, StringComparison.OrdinalIgnoreCase))
                    return false;
        }
        return true;
    }

    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Digest(JsonElement element, string key) =>
        !element.TryGetProperty(key, out JsonElement value) || value.ValueKind == JsonValueKind.Null
            ? null : ModelDiscoveryIdentity.NormalizeSha256(Text(element, key)) ?? throw new InvalidDataException(Failure);

    private static bool Positive(JsonElement value, out long size)
    {
        size = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out size) && size > 0;
    }

    private static readonly Regex LinkValue = new(@"^\s*<(?<url>[^<>]+)>\s*;\s*rel\s*=\s*(?:""(?<rel>[A-Za-z]+)""|(?<rel>[A-Za-z]+))\s*$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Cursor = new(@"\A[A-Za-z0-9_+/-]{1,1024}={0,2}\z", RegexOptions.CultureInvariant);
}
