using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server.Workflow;

internal static class WorkflowQueuedCancellationEndpoint
{
    private const int MaximumRequestBytes = 512;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 2
    };

    internal static void Map(WebApplication app)
    {
        app.MapPost("/api/v1/workflows/{id}" + WorkflowQueuedCancellation.RouteSuffix,
            (Func<HttpContext, string, TaskStore, Task<IResult>>)CancelAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaximumRequestBytes))
            .RequireDesktopOwner();
    }

    private static async Task<IResult> CancelAsync(HttpContext context, string id,
        [Microsoft.AspNetCore.Mvc.FromServices] TaskStore tasks)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!WorkflowStepStatusProjection.IsCanonicalId(id)) return Results.BadRequest();
        var request = await ReadExactAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        if (request?.IsValid() != true) return Results.BadRequest();
        // Keep the existing desktop marker as the only authority across the
        // bounded body read. A queue nonce never authenticates the caller.
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        try
        {
            var receipt = tasks.CancelQueuedWorkflowSteps(id, request, context.RequestAborted);
            return receipt is null ? Results.NotFound() : Results.Ok(receipt);
        }
        catch (InvalidDataException) { return Results.NotFound(); }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<WorkflowQueuedCancellationRequest?> ReadExactAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType() || request.ContentLength is <= 0 or > MaximumRequestBytes) return null;
        var body = new byte[MaximumRequestBytes + 1];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            int length = 0;
            while (length < body.Length)
            {
                int read = await request.Body.ReadAsync(body.AsMemory(length), deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
            }
            if (length is 0 or > MaximumRequestBytes
                || (request.ContentLength is long expected && expected != length)) return null;
            return JsonSerializer.Deserialize<WorkflowQueuedCancellationRequest>(body.AsSpan(0, length), Wire);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }
}
