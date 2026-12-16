using System.Text.Json.Serialization;

namespace PaRuX.Server.Knowledge;

/// <summary>Project only response-local equivalence of already admitted hits, not any index or archive identity.</summary>
internal static class ReturnedDocumentGroups
{
    internal static string?[] Create(IReadOnlyList<KnowledgeHit> hits)
    {
        var result = new string?[hits.Count];
        var groups = new Dictionary<(long FileId, string Hash, string Path, bool Previous), List<int>>();
        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            if (hit.IndexedFileId <= 0 || string.IsNullOrEmpty(hit.IndexedFileHash) || string.IsNullOrEmpty(hit.FilePath)) continue;
            // The archive index stores ordered names, but duplicate normalized names can represent
            // different members. Neither those names nor a citation proves a unique member.
            if (!hit.Position.ArchiveMemberPath.IsDefaultOrEmpty || ArchiveExtractor.IsArchivePath(hit.FilePath)) continue;
            var key = (hit.IndexedFileId, hit.IndexedFileHash, hit.FilePath, hit.IsPreviousIndexedVersion);
            if (!groups.TryGetValue(key, out var positions)) groups[key] = positions = new List<int>();
            positions.Add(i);
        }
        foreach (var group in groups.Values)
        {
            if (group.Count < 2) continue;
            string token = Guid.NewGuid().ToString("N");
            foreach (int i in group) result[i] = token;
        }
        return result;
    }
}

/// <summary>Optional desktop position proof, absent from the shared response shape.</summary>
internal static class SearchPositionProof
{
    internal static bool IsRequested(HttpContext context, bool? flag) =>
        flag == true && context.Request.Query["positionProof"].Count == 1
        && !Tunnel.TunnelBoundaryMiddleware.IsTunnel(context) && DesktopOwnerRouteExtensions.IsDesktopOwner(context);

    internal static object Project(KnowledgeHit hit, string? sourceUrl, string? returnedDocumentGroup, bool admitted) =>
        new SearchHitProjection(hit.FileName, hit.FilePath, hit.Citation, hit.Text, hit.Match, hit.Score, sourceUrl,
            hit.IsPreviousIndexedVersion, hit.Position.Page, hit.Position.Sheet, hit.Position.CellRange,
            hit.Position.Slide, hit.Position.Heading, returnedDocumentGroup, GetDigest(hit, admitted));

    private sealed record SearchHitProjection(string FileName, string FilePath, string Citation, string Text, string Match,
        double Score, string? SourceUrl, bool IsPreviousIndexedVersion, int? Page, string? Sheet, string? CellRange,
        int? Slide, string? Heading, string? ReturnedDocumentGroup,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IndexedPositionSha256);

    internal static string? GetDigest(KnowledgeHit hit, bool admitted)
    {
        if (!admitted || hit.IsPreviousIndexedVersion || hit.IndexedFileId <= 0
            || hit.IndexedFileHash is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)
            || !hit.Position.ArchiveMemberPath.IsDefaultOrEmpty || string.IsNullOrWhiteSpace(hit.FilePath))
            return null;

        // Only existing single native positions; an archive's outer bytes do
        // not establish the current identity of a styled/nested member.
        string extension = Path.GetExtension(hit.FilePath).ToLowerInvariant();
        bool positioned = extension switch
        {
            ".pdf" => hit.Position.Page is > 0 && hit.Position.Sheet is null && hit.Position.Slide is null,
            ".xlsx" => !string.IsNullOrWhiteSpace(hit.Position.Sheet) && hit.Position.Page is null && hit.Position.Slide is null,
            ".pptx" => hit.Position.Slide is > 0 && hit.Position.Page is null && hit.Position.Sheet is null,
            _ => false
        };
        return positioned ? hash : null;
    }
}
