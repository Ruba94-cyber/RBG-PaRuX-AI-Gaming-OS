using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration;

internal static class WorkflowStepStatusRead
{
    internal static IResult Handle(HttpContext context, string id, Func<string, AgentTaskDto?> readOrdinary,
        Func<string, WorkflowStepStatusProjection?> readProjected)
    {
        if (!context.Request.Headers.TryGetValue(WorkflowStepStatusProjection.HeaderName, out var negotiated))
        {
            // Existing desktop, browser and paired-device callers retain the ordinary GET.
            AgentTaskDto? task = readOrdinary(id);
            return task is not null ? Results.Ok(task) : Results.NotFound(new { error = "Task not found" });
        }

        context.Response.Headers.CacheControl = "no-store";
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (negotiated.Count != 1 || negotiated[0] != WorkflowStepStatusProjection.HeaderValue
            || !WorkflowStepStatusProjection.IsCanonicalId(id)) return Results.BadRequest();

        if (context.RequestAborted.IsCancellationRequested) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var status = readProjected(id);
        if (context.RequestAborted.IsCancellationRequested) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (status?.IsDisplayable(id) != true) return Results.NotFound();
        context.Response.Headers[WorkflowStepStatusProjection.HeaderName] = WorkflowStepStatusProjection.HeaderValue;
        return Results.Ok(status);
    }

    internal static WorkflowStepStatusProjection? Read(SqliteConnection connection, string id)
    {
        if (!WorkflowStepStatusProjection.IsCanonicalId(id)) return null;
        using var command = connection.CreateCommand();
        // Keep task bodies, logs and other fields out of both SQLite hydration and HTTP.
        command.CommandText = "SELECT id, status FROM agent_tasks WHERE id = $id AND length(status) BETWEEN 1 AND 10;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var observed = new WorkflowStepStatusProjection(reader.GetString(0), reader.GetString(1));
        return observed.IsDisplayable(id) ? observed : null;
    }
}
