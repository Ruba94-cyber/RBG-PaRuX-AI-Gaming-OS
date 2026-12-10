using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server;

internal static class GoalModeTaskAdmission
{
    internal static (AgentTaskDto Task, GoalTaskBindingDto Binding) Create(
        TaskStore tasks, GoalModeV2Store goals, GoalSpecificationVersionDto specification,
        CreateAgentTaskRequest request, bool mobile)
    {
        if (request.ParentId is not null || request.Goal != specification.Goal
            || request.DelegatedContext != GoalModeV2Store.BuildAcceptanceContext(specification))
            throw new InvalidDataException("The task does not match the reviewed goal specification.");
        AgentTaskDto task = tasks.CreateDeferred(request, TaskStore.GoalModeProvisioningStage);
        try
        {
            GoalTaskBindingDto binding = goals.BindTask(task.Id, specification);
            tasks.AppendLog(task.Id, (mobile ? "Goal Mode V2 mobile bind immutable to " : "Goal Mode V2 bound immutably to ")
                + $"{binding.GoalId} v{binding.GoalVersion} sha256={binding.ContentSha256}.");
            // The exact waiting task is not visible to dispatch before this point. These are
            // separate stores; an interruption may leave an inactive row, not a runnable prefix.
            tasks.QueueDeferred([task.Id], TaskStore.GoalModeProvisioningStage);
            task.Status = AgentTaskStatus.Queued;
            task.Stage = null;
            return (task, binding);
        }
        catch
        {
            // Best-effort terminal state. If storage is unavailable or the queue outcome
            // is ambiguous, do not delete, enqueue or retry anything.
            tasks.TryCancelUnqueuedGoalProvisioning(task.Id);
            throw;
        }
    }
}
