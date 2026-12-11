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
