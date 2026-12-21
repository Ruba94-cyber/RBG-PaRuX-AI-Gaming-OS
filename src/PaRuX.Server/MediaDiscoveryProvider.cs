using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Search hit as Hugging Face reports it. Everything here is publisher-declared and untrusted.</summary>
internal sealed class MediaRepoSummary
{
    public string Id { get; set; } = string.Empty;
    public string? Sha { get; set; }
    public long Downloads { get; set; }
    public long Likes { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
    /// <summary>false, or a gating mode (auto / manual / true) as text. Anything but "false" is refused.</summary>
    public string Gated { get; set; } = "false";
    public bool Private { get; set; }
    public bool Disabled { get; set; }
    public string? License { get; set; }
    public string? LicenseName { get; set; }
    public bool LicenseUnverified { get; set; }
    public string? PipelineTag { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool TagsUnverified { get; set; }
}

internal sealed record MediaSearchPage(bool NotModified, string? ETag, IReadOnlyList<MediaRepoSummary> Repos);

/// <summary>One file of a repository tree. Sha256 is the LFS oid exactly as listed (null for a non-LFS file).</summary>
internal sealed record MediaRepoFile(string Path, long SizeBytes, string? Sha256);

internal sealed class MediaDiscoveryFetchException(string code, string? detail = null) : Exception(detail ?? code)
{
    internal string Code { get; } = code;
}

/// <summary>Everything network-facing in media discovery. Tests use a fake; production is <see cref="HuggingFaceMediaDiscoveryProvider"/>.</summary>
internal interface IMediaDiscoveryProvider
{
    /// <summary>Searches models with one pipeline tag. <paramref name="knownETag"/> can make a single-page query conditional;
    /// NotModified validates that one cached page only. Multi-page pagination is bounded and fetched unconditionally.</summary>
    Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct);
    Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct);
    /// <summary>The model card text (README), truncated; null when the repository has none.</summary>
    Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct);
    /// <summary>Reads ONLY the safetensors header (8-byte length prefix then the JSON header) with HTTP Range requests.</summary>
    Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path, long fileBytes, CancellationToken ct);
}

internal sealed record MediaSearchQuery(string PipelineTag, string Sort, string[] Filters, int MaxPages, string? Search = null)
{
    internal string CacheKey => PipelineTag + "|" + Sort + "|" + string.Join(',', Filters)
        + (string.IsNullOrWhiteSpace(Search) ? string.Empty : "|" + Search);
}

/// <summary>
/// Hugging Face provider. Every request is an https GET to huggingface.co / hf.co hosts only (redirects are followed manually and
/// re-checked), is identified as PaRuX, and is bounded (page counts, body sizes, header size). The API base can be overridden with
/// <c>PARUX_MEDIA_DISCOVERY_API_BASE</c> for tests (https, or http on a loopback host).
/// </summary>
internal sealed class HuggingFaceMediaDiscoveryProvider : IMediaDiscoveryProvider
{
    private const int MaximumRepositoryTags = 64;
    internal const string BaseVariable = "PARUX_MEDIA_DISCOVERY_API_BASE";
    internal const int PageSize = 50;
    internal const int MaxJsonBytes = 4 * 1024 * 1024;
    internal const int MaxModelCardBytes = 64 * 1024;
    internal const int MaxTreePages = 3;
    private const int MaxRedirects = 4;
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _root;

    internal HuggingFaceMediaDiscoveryProvider(HttpClient? http = null, string? baseUrl = null)
    {
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        string configured = (baseUrl ?? Environment.GetEnvironmentVariable(BaseVariable) ?? "https://huggingface.co").Trim().TrimEnd('/');
        if (!Uri.TryCreate(configured, UriKind.Absolute, out Uri? uri) || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new MediaDiscoveryFetchException("unsafe_endpoint");
        _base = uri;
        _root = uri.GetLeftPart(UriPartial.Authority);
    }

    public async Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
    {
        var queryParams = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.PipelineTag))
            queryParams.Add("pipeline_tag=" + Uri.EscapeDataString(query.PipelineTag));
        if (!string.IsNullOrWhiteSpace(query.Search))
            queryParams.Add("search=" + Uri.EscapeDataString(query.Search));
        if (query.Filters.Length > 0)
            queryParams.Add("filter=" + Uri.EscapeDataString(string.Join(',', query.Filters)));
        queryParams.Add("sort=" + Uri.EscapeDataString(query.Sort));
        queryParams.Add("direction=-1");
        queryParams.Add("limit=" + PageSize);
        queryParams.Add("expand[]=downloads&expand[]=likes&expand[]=lastModified&expand[]=gated&expand[]=tags&expand[]=pipeline_tag&expand[]=sha&expand[]=cardData&expand[]=private&expand[]=disabled");
        var route = new Uri(_root + "/api/models?" + string.Join('&', queryParams));
        string? url = route.AbsoluteUri;
        string[] originalParameters = ReadQueryParameters(route).Order(StringComparer.Ordinal).ToArray();
        var requestedPages = new HashSet<string>(StringComparer.Ordinal);
        var repos = new List<MediaRepoSummary>();
        string? etag = null;
        int pageLimit = Math.Max(1, query.MaxPages);
        // A validator on the first page cannot attest any later page. Ignore even
        // persisted legacy first-page validators when this query can read more.
        EntityTagHeaderValue? requestedTag = pageLimit == 1 ? ParsePageValidator(knownETag) : null;
        string? validator = requestedTag?.ToString();
        for (int page = 0; page < pageLimit && url is not null; page++)
        {
            string? expectedCursor = SearchCursor(new Uri(url));
            using HttpResponseMessage response = await GetAsync(url, page == 0 ? validator : null, null, ct,
                candidate => SameSearchPage(candidate) && SearchCursor(candidate) == expectedCursor,
                "unexpected_search_page").ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (page != 0 || requestedTag is null
                    || HasContentRange(response) || !MatchesPageValidator(response, requestedTag))
                    throw new MediaDiscoveryFetchException("unverified_search_not_modified");
                return new MediaSearchPage(true, validator, Array.Empty<MediaRepoSummary>());
            }
            EnsureWholePage(response);
            if (pageLimit == 1) etag = ReadPageValidator(response)?.ToString();
            string json = await ReadBoundedStringAsync(response, MaxJsonBytes, ct).ConfigureAwait(false);
            repos.AddRange(ParseSearch(json));
            url = page + 1 < pageLimit ? NextLink(response) : null;
            if (url != null)
            {
                if (!Uri.TryCreate(route, url, out Uri? next) || !SameSearchResource(next))
                    throw new MediaDiscoveryFetchException("unexpected_search_page");
                string[] linkedParameters = ReadQueryParameters(next);
                string[] cursorParameters = linkedParameters.Where(IsSearchCursor).ToArray();
                if (cursorParameters is not [var cursor] || cursor.Length == "cursor=".Length
                    || !MatchesPublisherLink(linkedParameters.Where(p => !IsSearchCursor(p)).ToArray())
                    || !requestedPages.Add(cursor))
                    throw new MediaDiscoveryFetchException("unexpected_search_page");
                // Never send the publisher's query verbatim: even a cursor-only
                // continuation or an equivalent projection uses our original query.
                url = route.AbsoluteUri + "&" + cursor;
            }
        }
        return new MediaSearchPage(false, etag, repos);

        bool SameSearchResource(Uri candidate) =>
            string.Equals(candidate.GetLeftPart(UriPartial.Authority), _root, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.AbsolutePath, route.AbsolutePath, StringComparison.Ordinal)
            && string.IsNullOrEmpty(candidate.UserInfo) && string.IsNullOrEmpty(candidate.Fragment);

        bool MatchesPublisherLink(string[] fixedParameters)
        {
            if (fixedParameters.Length == 0) return true;
            // Hub pagination writes repeated expand= values for our expand[]=
            // request. Only permit that exact alias with the identical projection.
            const string hubExpand = "expand=";
            const string requestExpand = "expand%5B%5D=";
            if (fixedParameters.Any(p => p.StartsWith(hubExpand, StringComparison.Ordinal)))
            {
                if (fixedParameters.Any(p => p.StartsWith(requestExpand, StringComparison.Ordinal))) return false;
                fixedParameters = fixedParameters.Select(p => p.StartsWith(hubExpand, StringComparison.Ordinal)
                    ? requestExpand + p[hubExpand.Length..] : p).ToArray();
            }
            return fixedParameters.Order(StringComparer.Ordinal).SequenceEqual(originalParameters, StringComparer.Ordinal);
        }

        bool SameSearchPage(Uri candidate)
        {
            if (!SameSearchResource(candidate)) return false;
            string[] parameters = ReadQueryParameters(candidate);
            string[] cursors = parameters.Where(IsSearchCursor).ToArray();
            return (cursors.Length == 0 || (cursors.Length == 1 && cursors[0].Length > "cursor=".Length))
                && parameters.Where(p => !IsSearchCursor(p)).Order(StringComparer.Ordinal)
                    .SequenceEqual(originalParameters, StringComparer.Ordinal);
        }
    }

    private static string? SearchCursor(Uri uri) => ReadQueryParameters(uri).FirstOrDefault(IsSearchCursor);

    private static bool IsSearchCursor(string parameter) => parameter.StartsWith("cursor=", StringComparison.Ordinal);

    private static string[] ReadQueryParameters(Uri uri) => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(part =>
        {
            int divider = part.IndexOf('=');
            return divider < 0 ? Normalize(part) : Normalize(part[..divider]) + "=" + Normalize(part[(divider + 1)..]);
        }).ToArray();

    private static string Normalize(string escaped) => Uri.EscapeDataString(WebUtility.UrlDecode(escaped));

    private static EntityTagHeaderValue? ParsePageValidator(string? value) =>
        value is { Length: > 0 and <= 1024 }
            && EntityTagHeaderValue.TryParse(value, out EntityTagHeaderValue? tag) && tag.Tag != "*" ? tag : null;

    private static EntityTagHeaderValue? ReadPageValidator(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues("ETag", out HeaderStringValues values) || values.Count != 1)
            return null;
        return ParsePageValidator(values.Single());
    }

    private static bool MatchesPageValidator(HttpResponseMessage response, EntityTagHeaderValue requested)
    {
        // A 304 may omit ETag. If provided, If-None-Match uses weak comparison:
        // the exact opaque tag must agree, regardless of the weakness marker.
        return !response.Headers.NonValidated.Contains("ETag")
            || (ReadPageValidator(response) is { } reported
                && string.Equals(requested.Tag, reported.Tag, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
    {
        string pinned = RequirePublisherRevision(repoId, revision);
        var route = new Uri(_root + "/api/models/" + EscapePath(repoId) + "/tree/" + Uri.EscapeDataString(pinned));
        string? url = route.AbsoluteUri + "?recursive=true&limit=1000";
        var files = new Dictionary<string, MediaRepoFile>(StringComparer.Ordinal);
        for (int page = 0; page < MaxTreePages && url is not null; page++)
        {
            using HttpResponseMessage response = await GetAsync(url, null, null, ct, SameTree).ConfigureAwait(false);
            EnsureWholePage(response);
            foreach (MediaRepoFile file in ParseTree(await ReadBoundedStringAsync(response, MaxJsonBytes, ct).ConfigureAwait(false)))
            {
                if (IsCheckpointPath(file.Path) && files.TryGetValue(file.Path, out MediaRepoFile? prior) && prior != file)
                    throw new MediaDiscoveryFetchException("conflicting_tree_file", "The publisher returned different metadata for the same file.");
                files[file.Path] = file;
            }
            url = NextLink(response);
            if (url != null)
            {
                if (!Uri.TryCreate(route, url, out Uri? next) || !SameTree(next))
                    throw new MediaDiscoveryFetchException("unexpected_tree_page", "The publisher pagination points outside the selected repository revision.");
                url = next.AbsoluteUri;
            }
        }
        if (url != null)
            throw new MediaDiscoveryFetchException("incomplete_tree", "The complete publisher file listing exceeds this bounded discovery pass.");
        return files.Values.ToArray();

        bool SameTree(Uri candidate) => string.Equals(candidate.GetLeftPart(UriPartial.Authority), _root, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.AbsolutePath, route.AbsolutePath, StringComparison.Ordinal)
            && string.IsNullOrEmpty(candidate.UserInfo) && string.IsNullOrEmpty(candidate.Fragment);
    }

    public async Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct)
    {
        string pinned = RequirePublisherRevision(repoId, revision);
        string url = _root + "/" + EscapePath(repoId) + "/raw/" + Uri.EscapeDataString(pinned) + "/README.md";
        using HttpResponseMessage response = await GetAsync(url, null, null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(response);
        return await ReadBoundedStringAsync(response, MaxModelCardBytes, ct, truncate: true).ConfigureAwait(false);
    }

    public async Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path, long fileBytes, CancellationToken ct)
    {
        string pinned = RequirePublisherRevision(repoId, revision);
        if (!ModelDiscoveryIdentity.IsSafeRepoFilePath(path))
            throw new MediaDiscoveryFetchException("invalid_file_identity", "The publisher file is not a supported repository-relative path.");
        string url = _root + "/" + EscapePath(repoId) + "/resolve/" + Uri.EscapeDataString(pinned) + "/" + EscapePath(path);
        byte[] prefix = await RangeAsync(url, 0, 7, fileBytes, ct).ConfigureAwait(false);
        if (prefix.Length != 8) throw new MediaDiscoveryFetchException("bad_range_response");
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(prefix);
        if (length == 0 || length > SafetensorsHeaderReader.MaxHeaderBytes)
            throw new InvalidDataException("The safetensors header length is outside the accepted range.");
        byte[] header = await RangeAsync(url, 8, 8 + (long)length - 1, fileBytes, ct).ConfigureAwait(false);
        if ((ulong)header.Length != length) throw new MediaDiscoveryFetchException("bad_range_response");
        return ReadHeader(prefix, header, fileBytes);
    }

    /// <summary>Pure: validates a header that was fetched in two ranges, using the file size from the listing.</summary>
    internal static SafetensorsHeader ReadHeader(byte[] prefix, byte[] header, long fileBytes)
    {
        var all = new byte[prefix.Length + header.Length];
        Buffer.BlockCopy(prefix, 0, all, 0, prefix.Length);
        Buffer.BlockCopy(header, 0, all, prefix.Length, header.Length);
        using var stream = new PrefixOnlyStream(all, fileBytes);
        return SafetensorsHeaderReader.Read(stream);
    }

    private async Task<byte[]> RangeAsync(string url, long from, long to, long fileBytes, CancellationToken ct)
    {
        if (from < 0 || from > to || to >= fileBytes)
            throw new MediaDiscoveryFetchException("bad_range_response");
        using HttpResponseMessage response = await GetAsync(url, null, (from, to), ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new MediaDiscoveryFetchException("range_not_supported", "The host did not honour a Range request, so the header was not read.");
        var range = response.Content.Headers.ContentRange;
        if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || range.From != from || range.To != to || range.Length != fileBytes)
            throw new MediaDiscoveryFetchException("bad_range_response", "The header response did not match the requested bytes and published file size.");
        long expected = to - from + 1;
        if (response.Content.Headers.ContentLength is { } cl && cl != expected) throw new MediaDiscoveryFetchException("bad_range_response");
        using Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[expected];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await body.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
        }
        if (read != buffer.Length) throw new MediaDiscoveryFetchException("bad_range_response");
        return buffer;
    }

    private async Task<HttpResponseMessage> GetAsync(string url, string? ifNoneMatch, (long From, long To)? range, CancellationToken ct,
        Func<Uri, bool>? resourceAllowed = null, string resourceError = "unexpected_tree_page")
    {
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            Uri uri = new(url);
            if (!IsAllowedHost(uri)) throw new MediaDiscoveryFetchException("unsafe_redirect");
            if (resourceAllowed != null && !resourceAllowed(uri)) throw new MediaDiscoveryFetchException(resourceError);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
            if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            if (range is { } r) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(r.From, r.To);
            HttpResponseMessage response;
            try { response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex) { throw new MediaDiscoveryFetchException("offline", ex.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MediaDiscoveryFetchException("timeout"); }
            if ((int)response.StatusCode is >= 300 and < 400 && response.StatusCode != HttpStatusCode.NotModified)
            {
                Uri? target = response.Headers.Location is { } loc ? (loc.IsAbsoluteUri ? loc : new Uri(uri, loc)) : null;
                response.Dispose();
                if (target is null) throw new MediaDiscoveryFetchException("bad_redirect");
                url = target.ToString();
                continue;
            }
            return response;
        }
        throw new MediaDiscoveryFetchException("too_many_redirects");
    }

    private bool IsAllowedHost(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            string h = uri.Host.ToLowerInvariant();
            if (h == "huggingface.co" || h.EndsWith(".huggingface.co", StringComparison.Ordinal) || h == "hf.co" || h.EndsWith(".hf.co", StringComparison.Ordinal))
                return true;
        }
        // The (test-only) configured base host is always allowed, nothing else.
        return string.Equals(uri.Host, _base.Host, StringComparison.OrdinalIgnoreCase) && uri.Scheme == _base.Scheme && uri.Port == _base.Port;
    }

    private static bool HasContentRange(HttpResponseMessage response) =>
        response.Content.Headers.NonValidated.Contains("Content-Range")
        || response.Headers.NonValidated.Contains("Content-Range");

    private static void EnsureWholePage(HttpResponseMessage response)
    {
        EnsureSuccess(response);
        if (response.StatusCode != HttpStatusCode.OK || HasContentRange(response))
            throw new MediaDiscoveryFetchException("incomplete_catalogue_page");
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        int code = (int)response.StatusCode;
        throw new MediaDiscoveryFetchException(code == 429 ? "rate_limited" : code >= 500 ? "server_error" : "http_" + code);
    }

    private static string? NextLink(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out IEnumerable<string>? values)) return null;
        foreach (string value in values)
            foreach (string part in value.Split(','))
            {
                if (!part.Contains("rel=\"next\"", StringComparison.Ordinal)) continue;
                int a = part.IndexOf('<'), b = part.IndexOf('>');
                if (a >= 0 && b > a) return part[(a + 1)..b];
            }
        return null;
    }

    private static async Task<string> ReadBoundedStringAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct, bool truncate = false)
    {
        using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[Math.Min(maxBytes, 64 * 1024)];
        using var ms = new MemoryStream();
        while (true)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) break;
            if (ms.Length + n > maxBytes)
            {
                if (!truncate) throw new MediaDiscoveryFetchException("response_too_large");
                ms.Write(buffer, 0, (int)(maxBytes - ms.Length));
                break;
            }
            ms.Write(buffer, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string RequirePublisherRevision(string repoId, string revision)
    {
        if (!ModelDiscoveryIdentity.IsSafeRepoId(repoId) || ModelRevisionIdentity.Normalize(revision) is not { } exact)
            throw new MediaDiscoveryFetchException("invalid_repository_revision", "A valid publisher repository and exact commit revision are required.");
        return exact;
    }

    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Pure parser for the model-search array. Unknown or malformed rows are skipped, never guessed.</summary>
    internal static List<MediaRepoSummary> ParseSearch(string json)
    {
        var list = new List<MediaRepoSummary>();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }); }
        catch (JsonException) { throw new MediaDiscoveryFetchException("bad_json"); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new MediaDiscoveryFetchException("bad_json");
            foreach (JsonElement e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string? id = Text(e, "id") ?? Text(e, "modelId");
                if (id is null || !ModelDiscoveryIdentity.IsSafeRepoId(id)) continue;
                bool privateKnown = e.TryGetProperty("private", out JsonElement privacy)
                    && privacy.ValueKind is JsonValueKind.True or JsonValueKind.False;
                bool disabledKnown = e.TryGetProperty("disabled", out JsonElement disabled)
                    && disabled.ValueKind is JsonValueKind.True or JsonValueKind.False;
                string gate = MediaDiscoveryPolicy.UnverifiedAccessFlags;
                bool conflictingCase = e.EnumerateObject().Any(p => p.Name is not ("private" or "disabled" or "gated")
                    && (p.Name.Equals("private", StringComparison.OrdinalIgnoreCase)
                        || p.Name.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                        || p.Name.Equals("gated", StringComparison.OrdinalIgnoreCase)));
                if (privateKnown && disabledKnown && !conflictingCase && e.TryGetProperty("gated", out JsonElement observedGate))
                    gate = observedGate.ValueKind switch
                    {
                        JsonValueKind.False => "false",
                        JsonValueKind.True => "true",
                        JsonValueKind.String when observedGate.GetString() is "auto" or "manual" => observedGate.GetString()!,
                        _ => MediaDiscoveryPolicy.UnverifiedAccessFlags
                    };
                var s = new MediaRepoSummary
                {
                    Id = id, Sha = Text(e, "sha"), Downloads = Num(e, "downloads"), Likes = Num(e, "likes"),
                    PipelineTag = Text(e, "pipeline_tag"),
                    Private = privateKnown && privacy.ValueKind == JsonValueKind.True,
                    Disabled = disabledKnown && disabled.ValueKind == JsonValueKind.True,
                    Gated = gate
                };
                if (!e.EnumerateObject().Any(p => p.Name != "lastModified"
                        && p.Name.Equals("lastModified", StringComparison.OrdinalIgnoreCase))
                    && Text(e, "lastModified") is { Length: <= 64 } lm
                    && (lm.EndsWith("Z", StringComparison.Ordinal) || lm.EndsWith("+00:00", StringComparison.Ordinal))
                    && e.GetProperty("lastModified").TryGetDateTimeOffset(out DateTimeOffset updated)
                    && updated.Offset == TimeSpan.Zero && updated.Year >= 2000)
                    s.LastModifiedUtc = updated.UtcDateTime;
                // Do not infer the Standard lane from a bounded prefix. A present
                // tag observation is accepted only when the entire list is usable.
                bool aliasedTags = e.EnumerateObject().Any(p => p.Name != "tags"
                    && p.Name.Equals("tags", StringComparison.OrdinalIgnoreCase));
                s.TagsUnverified = aliasedTags || (e.TryGetProperty("tags", out JsonElement tags)
                    && !TryReadCompleteTags(tags, s.Tags));
                try { s.LicenseUnverified = !TryReadLicense(e, s); }
                catch (InvalidOperationException) { s.LicenseUnverified = true; }
                list.Add(s);
            }
        }
        return list;
    }

    // Metadata can show a single ID in the card, in tags, or in both. The
    // downloader reviews one licence, so it cannot interpret competing IDs as
    // either dual licensing or a first-value choice on the owner's behalf.
    private static bool TryReadLicense(JsonElement repo, MediaRepoSummary row)
    {
        string? id = null;
        string? name = null;
        if (HasCaseAlias(repo, "cardData")) return false;
        if (repo.TryGetProperty("cardData", out JsonElement card) && card.ValueKind != JsonValueKind.Null)
        {
            if (card.ValueKind != JsonValueKind.Object || HasCaseAlias(card, "license")
                || HasCaseAlias(card, "license_name")) return false;
            if (card.TryGetProperty("license", out JsonElement declaration))
            {
                if (declaration.ValueKind == JsonValueKind.Array)
                {
                    if (declaration.GetArrayLength() is 0 or > 16) return false;
                    foreach (JsonElement entry in declaration.EnumerateArray())
                        if (!AdmitElement(entry)) return false;
                }
                else if (!AdmitElement(declaration)) return false;
            }
            if (card.TryGetProperty("license_name", out JsonElement named) && named.ValueKind != JsonValueKind.Null)
            {
                if (named.ValueKind != JsonValueKind.String) return false;
                name = named.GetString()?.Trim();
                if (name is not { Length: > 0 and <= 240 } || name.Any(c => char.IsControl(c)
                    || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                        or System.Globalization.UnicodeCategory.LineSeparator
                        or System.Globalization.UnicodeCategory.ParagraphSeparator)) return false;
            }
        }
        const string prefix = "license:";
        foreach (string tag in row.Tags)
            if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !Admit(tag[prefix.Length..]))
                return false;
        row.License = id;
        row.LicenseName = name;
        return true;

        bool AdmitElement(JsonElement entry) => entry.ValueKind == JsonValueKind.String && Admit(entry.GetString());
        bool Admit(string? value)
        {
            string? observed = value?.Trim();
            if (observed is not { Length: > 0 and <= 80 } || observed.Any(c =>
                    !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '+' or '-' or '_'))) return false;
            if (id is not null) return string.Equals(id, observed, StringComparison.OrdinalIgnoreCase);
            id = observed;
            return true;
        }
    }

    private static bool HasCaseAlias(JsonElement element, string propertyName) =>
        element.EnumerateObject().Any(p => p.Name != propertyName
            && p.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase));

    private static bool TryReadCompleteTags(JsonElement tags, List<string> result)
    {
        if (tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() > MaximumRepositoryTags)
            return false;
        foreach (JsonElement tag in tags.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String) return false;
            string? value;
            try { value = tag.GetString(); }
            catch (InvalidOperationException) { return false; }
            if (value is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(value)) return false;
            result.Add(value);
        }
        return true;
    }

    private static bool IsCheckpointPath(string path) =>
        path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase);

    /// <summary>Pure parser for a tree page: only files, with the LFS oid when present.</summary>
    internal static List<MediaRepoFile> ParseTree(string json)
    {
        var list = new List<MediaRepoFile>();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }); }
        catch (JsonException) { throw new MediaDiscoveryFetchException("bad_json"); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new MediaDiscoveryFetchException("bad_json");
            foreach (JsonElement e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (HasCaseAlias(e, "type") || HasCaseAlias(e, "path"))
                    throw BadTreeIdentity();
                if (Text(e, "type") != "file" || Text(e, "path") is not { } path
                    || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path)) continue;
                long size = Num(e, "size");
                // Only checkpoint formats can enter this discovery pipeline.
                // Keep ancillary inventory names, but never let their LFS metadata
                // become evidence for a candidate or invalidate an unrelated pin.
                if (!IsCheckpointPath(path))
                {
                    if (size > 0) list.Add(new MediaRepoFile(path, size, null));
                    continue;
                }
                if (HasCaseAlias(e, "size") || HasCaseAlias(e, "lfs"))
                    throw BadTreeIdentity();
                string? sha = null;
                if (e.TryGetProperty("lfs", out JsonElement lfs) && lfs.ValueKind != JsonValueKind.Null)
                {
                    if (lfs.ValueKind != JsonValueKind.Object || HasCaseAlias(lfs, "size")
                        || HasCaseAlias(lfs, "oid") || HasCaseAlias(lfs, "sha256"))
                        throw BadTreeIdentity();

                    long lfsSize = Num(lfs, "size");
                    if (lfs.TryGetProperty("size", out _) && (lfsSize == 0
                        || (e.TryGetProperty("size", out _) && size != lfsSize)))
                        throw BadTreeIdentity();
                    if (lfsSize > 0) size = lfsSize;

                    string? oid = ModelDiscoveryIdentity.NormalizeSha256(Text(lfs, "oid"));
                    string? modern = ModelDiscoveryIdentity.NormalizeSha256(Text(lfs, "sha256"));
                    if ((oid is not null && HasNonNull(lfs, "sha256") && oid != modern)
                        || (modern is not null && HasNonNull(lfs, "oid") && modern != oid))
                        throw BadTreeIdentity();
                    sha = modern ?? oid;
                }
                if (size > 0) list.Add(new MediaRepoFile(path, size, sha));
            }
        }
        return list;

        static bool HasNonNull(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null;

        static MediaDiscoveryFetchException BadTreeIdentity() =>
            new("conflicting_tree_file", "The publisher returned ambiguous metadata for a repository file.");
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? Math.Max(0, n) : 0;

    /// <summary>A seekable stream that reports the real file length but only holds the first bytes. Reading past them is a bug.</summary>
    private sealed class PrefixOnlyStream(byte[] prefix, long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= prefix.Length) throw new InvalidDataException("The header reader asked for bytes beyond the downloaded range.");
            int n = (int)Math.Min(count, prefix.Length - _position);
            Buffer.BlockCopy(prefix, (int)_position, buffer, offset, n);
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) =>
            _position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
