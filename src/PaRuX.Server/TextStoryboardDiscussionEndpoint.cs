using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static partial class TextStoryboardDiscussionEndpoint
{
    private const int MaximumRequestBytes = 24 * 1024;
    private static readonly ComicOperationAdmission Operations = new(TimeProvider.System);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6
    };
    private sealed record Reply([property: JsonPropertyName("reply")] string? Text);
    internal sealed record Observation(string Content, string ModelFile, string? Backend, bool UsedFallback, Func<bool> IsCurrent);

    internal static async Task<IResult> HandleAsync(HttpContext context,
        Func<StoryboardDiscussionRequest, CancellationToken, Task<Observation?>> observe)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(403);
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
        if (context.Request.ContentLength > MaximumRequestBytes) return Results.StatusCode(413);
        CancellationToken ct = context.RequestAborted;
        var body = new byte[MaximumRequestBytes + 1];
        StoryboardDiscussionRequest? request;
        try
        {
            int read = await context.Request.Body.ReadAtLeastAsync(body, body.Length, false, ct);
            if (read > MaximumRequestBytes) return Results.StatusCode(413);
            request = JsonSerializer.Deserialize<StoryboardDiscussionRequest>(body.AsSpan(0, read), Wire);
        }
        catch (JsonException) { return Results.BadRequest(); }
        finally { Array.Clear(body); }
        if (request?.IsValid() != true) return Results.BadRequest();
        ct.ThrowIfCancellationRequested();
        using IDisposable? reservation = Operations.TryBegin(Guid.ParseExact(request.RequestId, "N"));
        if (reservation is null) return Results.StatusCode(412);

        var result = await observe(request, ct);
        ct.ThrowIfCancellationRequested();
        if (result is null || result.UsedFallback || !result.IsCurrent()
            || ComicStoryResponse.VerifiedDisplayBackend(result.ModelFile, result.Backend) is not { } backend)
            return Results.StatusCode(412);
        if (result.Content is not { Length: > 0 and <= 12_000 }) return Results.StatusCode(422);
        Reply? response;
        try { response = JsonSerializer.Deserialize<Reply>(result.Content, Wire); }
        catch (JsonException) { return Results.StatusCode(422); }
        if (response?.Text is not { } reply || !StoryboardDiscussionRequest.ValidLine(reply, 1600))
            return Results.StatusCode(422);
        ct.ThrowIfCancellationRequested();
        return result.IsCurrent()
            ? Results.Ok(new StoryboardDiscussionResponse(request.RequestId, request.Identity, request.RequestSha256(), reply,
                result.ModelFile, backend, ComicStoryResponse.ReviewedResidentStandard))
            : Results.StatusCode(412);
    }
}
