using Microsoft.AspNetCore.Http;

namespace PaRuX.Server;

internal static class MediaJobStatusEndpoints
{
    public static IResult GetById(string id, MediaJobService jobs) =>
        jobs.Get(id) is { } job
            ? Results.Ok(job)
            : Results.NotFound(new { error = "Job not found" });

    public static IResult GetMetadataById(string id, MediaJobService jobs) =>
        Guid.TryParseExact(id, "N", out _) && jobs.GetMetadata(id) is { } job
            ? Results.Ok(job)
            : Results.NotFound(new { error = "Job not found" });
}
