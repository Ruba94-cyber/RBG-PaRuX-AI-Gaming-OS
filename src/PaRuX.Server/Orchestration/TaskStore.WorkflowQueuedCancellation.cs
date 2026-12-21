using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration;

public sealed partial class TaskStore
{
    private const string UnstartedQueuedWorkflowStepSql = """
        status = $queued AND stage IS NULL AND progress_percent = 0 AND updated_utc = created_utc
        AND execution_attempt_id IS NULL AND execution_owner_pid IS NULL AND execution_owner_start_ticks IS NULL
        AND NOT EXISTS (SELECT 1 FROM agent_tasks child WHERE child.parent_id = $id)
        """;

    // Do not call generic per-task cancellation: that could stop running
    // attempts or descendants outside this exact queue receipt.
    internal WorkflowQueuedCancellationReceipt? CancelQueuedWorkflowSteps(string workflowId,
        WorkflowQueuedCancellationRequest request, CancellationToken ct)
    {
        if (!WorkflowStepStatusProjection.IsCanonicalId(workflowId) || !request.IsValid()) return null;
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            // The queue receipt already lives in this exact database. Do not initialize a
            // missing store, and bound a busy writer instead of waiting like a background job.
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 1
            }.ConnectionString);
            connection.Open();
            using SqliteTransaction write = connection.BeginTransaction(deferred: false);
            var identity = new WorkflowQueueIdentity(request.Nonce, workflowId, request.InputSha256);
            var ids = ReadWorkflowQueueReceipt(connection, write, identity);
            if (ids is null || ids.Any(id => !WorkflowStepStatusProjection.IsCanonicalId(id))) return null;

            var unstarted = new List<string>();
            int settled = 0, nonterminal = 0;
            using var read = connection.CreateCommand();
            read.Transaction = write;
            read.CommandText = "SELECT status, (" + UnstartedQueuedWorkflowStepSql
                + ") FROM agent_tasks WHERE id = $id AND parent_id IS NULL;";
            read.Parameters.AddWithValue("$queued", AgentTaskStatus.Queued);
            var selected = read.Parameters.Add("$id", SqliteType.Text);
            foreach (string id in ids)
            {
                ct.ThrowIfCancellationRequested();
                selected.Value = id;
                using var observed = read.ExecuteReader();
                if (!observed.Read() || !AgentTaskStatus.All.Contains(observed.GetString(0))) return null;
                string status = observed.GetString(0);
                if (AgentTaskStatus.Terminal.Contains(status))
                    settled++;
                else if (!observed.IsDBNull(1) && observed.GetInt64(1) == 1
                    && !LiveExecutionLeases.ContainsKey(LeaseRegistryKey(id)))
                    unstarted.Add(id);
                else
                    nonterminal++;
            }

            using var update = connection.CreateCommand();
            update.Transaction = write;
            update.CommandText = """
                UPDATE agent_tasks SET status = $cancelled, stage = $stage, updated_utc = $updated
                WHERE id = $id AND parent_id IS NULL AND
                """.TrimEnd() + " " + UnstartedQueuedWorkflowStepSql + ";";
            update.Parameters.AddWithValue("$cancelled", AgentTaskStatus.Cancelled);
            update.Parameters.AddWithValue("$queued", AgentTaskStatus.Queued);
            update.Parameters.AddWithValue("$stage", "Queued workflow step cancelled by owner");
            update.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            var changed = update.Parameters.Add("$id", SqliteType.Text);
            foreach (string id in unstarted)
            {
                ct.ThrowIfCancellationRequested();
                changed.Value = id;
                if (update.ExecuteNonQuery() != 1) return null;
            }

            ct.ThrowIfCancellationRequested();
            write.Commit();
            return new(request.Nonce, workflowId, unstarted.Count, settled, nonterminal);
        }
    }
}
