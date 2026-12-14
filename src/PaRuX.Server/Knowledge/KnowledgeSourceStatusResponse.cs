namespace PaRuX.Server.Knowledge;

internal static class KnowledgeSourceStatusResponse
{
    private sealed record CacheGuidance(string Code);
    private static readonly CacheGuidance ArchiveRescanRequired = new("archive_rescan_required");
    private static readonly CacheGuidance PresentationRescanRequired = new("presentation_rescan_required");
    private static readonly CacheGuidance WorkbookRescanRequired = new("workbook_rescan_required");
    private static readonly CacheGuidance WordRescanRequired = new("word_rescan_required");

    internal static IResult Create(HttpContext context, string sourceId, KnowledgeIndex index, KnowledgeJobStatus? job)
    {
        var (files, chunks) = index.Stats(sourceId);
        IReadOnlyList<IndexFileProblem> problems = index.Problems(sourceId);
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context))
            return Results.Ok(new { job = job is { ControlRevision: not null } ? job with { ControlRevision = null } : job,
                files, chunks, problems });

        if (job?.ControlRevision is not null) context.Response.Headers.CacheControl = "no-store";
        bool archiveRescan = index.HasWithheldArchiveRows(sourceId);
        bool presentationRescan = index.HasWithheldPresentationRows(sourceId);
        bool wordRescan = index.HasWithheldWordRows(sourceId);
        bool workbookRescan = index.HasWithheldWorkbookRows(sourceId);
        if (!archiveRescan && !presentationRescan && !wordRescan && !workbookRescan)
            return Results.Ok(new { job, files, chunks, problems });

        context.Response.Headers.CacheControl = "no-store";
        var response = new Dictionary<string, object?> { ["job"] = job, ["files"] = files, ["chunks"] = chunks, ["problems"] = problems };
        if (archiveRescan) response["archiveCacheGuidance"] = ArchiveRescanRequired;
        if (presentationRescan) response["presentationCacheGuidance"] = PresentationRescanRequired;
        if (wordRescan) response["wordCacheGuidance"] = WordRescanRequired;
        if (workbookRescan) response["workbookCacheGuidance"] = WorkbookRescanRequired;
        return Results.Ok(response);
    }
}
