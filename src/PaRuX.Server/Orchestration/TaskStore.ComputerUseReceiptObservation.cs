using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration;

internal sealed record ReviewedComputerUseReceiptIdentity(
    string Id, string Role, string Status, string? VerificationStatus, Guid ComputerUseRunId, string ResultFingerprint)
{
    public override string ToString() => "Private Command Center receipt identity";
}

public sealed partial class TaskStore
{
    internal ReviewedComputerUseReceiptIdentity? ObserveComputerUseReceipt(string id, bool includePending = false)
    {
        if (!Guid.TryParseExact(id, "N", out var task) || task == Guid.Empty || task.ToString("N") != id) return null;
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            // The verification read must not even select the goal, context, error, or path.
            command.CommandText = """
                SELECT status, verification_status, computer_use_run_id, result_json
                FROM agent_tasks WHERE id = $id AND role COLLATE BINARY = 'computer-use'
                    AND (
                        (status IN ('completed','failed','cancelled')
                            AND (verification_status IS NULL OR verification_status IN ('pass','fail','error','inconclusive','unverified')))
                        OR ($pending = 1 AND status = 'verifying'
                            AND (verification_status IS NULL OR verification_status = 'unverified'))
                    )
                    AND typeof(computer_use_run_id) = 'text' AND length(computer_use_run_id) = 32
                    AND typeof(result_json) = 'text' AND length(CAST(result_json AS BLOB)) BETWEEN 1 AND $maximum;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$pending", includePending ? 1 : 0);
            command.Parameters.AddWithValue("$maximum", ComputerUseReceiptObservation.MaximumResultBytes);
            using SqliteDataReader row = command.ExecuteReader();
            if (!row.Read() || !Guid.TryParseExact(row.GetString(2), "N", out var run) || run == Guid.Empty
                || run.ToString("N") != row.GetString(2)
                || ComputerUseReceiptObservation.Fingerprint(row.GetString(3)) is not { } fingerprint) return null;
            return new(id, "computer-use", row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), run, fingerprint);
        }
    }
}

internal static class ReviewedComputerUseReceiptEndpoints
{
    internal static void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/v1/orchestrator/tasks/{id}/receipt-observation",
            (string id, TaskStore tasks, HttpContext http) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                bool includePending = false;
                if (http.Request.Query.TryGetValue(ComputerUseReceiptObservation.PendingReviewQuery, out var requested))
                {
                    if (requested.Count != 1 || requested[0] != ComputerUseReceiptObservation.PendingReviewValue)
                        return Results.BadRequest();
                    includePending = true;
                }
                return tasks.ObserveComputerUseReceipt(id, includePending) is { } current
                    ? Results.Ok(current) : Results.NotFound();
            }).RequireDesktopOwner();
}
