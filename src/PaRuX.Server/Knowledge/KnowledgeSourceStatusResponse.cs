namespace PaRuX.Server.Knowledge;

internal static class KnowledgeSourceStatusResponse
{
    private sealed record ArchiveCacheGuidance(string Code);
    private static readonly ArchiveCacheGuidance RescanRequired = new("archive_rescan_required");

    internal static IResult Create(HttpContext context, string sourceId, KnowledgeIndex index, KnowledgeJobStatus? job)
    {
        var (files, chunks) = index.Stats(sourceId);
        IReadOnlyList<IndexFileProblem> problems = index.Problems(sourceId);
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context) || !index.HasWithheldArchiveRows(sourceId))
            return Results.Ok(new { job, files, chunks, problems });

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { job, files, chunks, problems, archiveCacheGuidance = RescanRequired });
    }
}
