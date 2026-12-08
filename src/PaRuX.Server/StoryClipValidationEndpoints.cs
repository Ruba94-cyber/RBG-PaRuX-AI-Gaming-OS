using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class StoryClipValidationEndpoints
{
    internal static async Task<IResult> Validate(HttpContext context, MediaJobService jobs)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        // A storyboard has at most 12 clip tuples. Read a fixed bound before deserializing.
        const int maxRequestBytes = 8192;
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength is > maxRequestBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        byte[] body = new byte[maxRequestBytes + 1];
        int total = 0;
        while (total < body.Length)
        {
            int read = await context.Request.Body.ReadAsync(body.AsMemory(total), context.RequestAborted);
            if (read == 0) break;
            total += read;
        }
        if (total > maxRequestBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        StoryClipCheckRequest? request;
        try
        {
            request = System.Text.Json.JsonSerializer.Deserialize<StoryClipCheckRequest>(body.AsSpan(0, total),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.BadRequest(new { error = "A valid ordered story clip request is required." });
        }

        if (!StoryClipProvenance.ValidRequest(request))
            return Results.BadRequest(new { error = "A valid ordered story clip request is required." });
        try
        {
            StoryClipCheckResult? result = await jobs.VerifyStoryClipsAsync(request!, context.RequestAborted);
            return result == null
                ? Results.NotFound(new { error = "The exact completed story clips could not be verified." })
                : Results.Ok(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Story clip receipts are temporarily unavailable.", statusCode: 503);
        }
    }
}
