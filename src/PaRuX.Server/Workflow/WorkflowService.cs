using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server.Workflow;

/// <summary>
/// Workflow Builder: validates each immutable template version and instantiates it as a real
/// dependency-respecting task graph through TaskStore. A revision points to exactly one previous
/// version; branching from a version that already has a successor is rejected so version numbers
/// remain a simple, explainable linear history.
/// </summary>
public sealed class WorkflowService
{
    public const int MaximumSteps = 64;
    public const int MaximumGoalCharacters = 16_000;
    public const int MaximumInputCharacters = 64_000;

    private readonly WorkflowStore _store;
    private readonly TaskStore _tasks;

    public WorkflowService(WorkflowStore store, TaskStore tasks)
    {
        _store = store;
        _tasks = tasks;
    }

    public WorkflowDto Create(CreateWorkflowRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new InvalidDataException("A workflow name is required.");
        if (request.Steps == null || request.Steps.Count == 0) throw new InvalidDataException("A workflow needs at least one step.");
        if (request.Steps.Count > MaximumSteps)
            throw new InvalidDataException($"A workflow may contain at most {MaximumSteps} steps.");

        for (int i = 0; i < request.Steps.Count; i++)
        {
            WorkflowStepTemplate step = request.Steps[i];
            if (string.IsNullOrWhiteSpace(step.Goal))
                throw new InvalidDataException($"Step {i} needs a non-empty goal.");
            if (step.Goal.Length > MaximumGoalCharacters)
                throw new InvalidDataException($"Step {i} goal exceeds the {MaximumGoalCharacters}-character limit.");
            if (!string.IsNullOrWhiteSpace(step.Role)
                && !AgentWorkerService.CanExecute(step.Role)
                && !AgentWorkerService.RequiresDesktopWorker(step.Role))
                throw new InvalidDataException(
                    $"Step {i} uses unknown or non-executable agent role \"{step.Role}\". " +
                    "Known executable roles are planner, research, review, documentation, testing, security, coding, binary-analysis, ui-verification, and computer-use.");

            // A duplicate dependency does not add meaning and would otherwise produce duplicate
            // task ids in the instantiated graph. Normalize once at creation so the persisted
            // template itself is canonical, not only each individual run.
            step.DependsOnStepIndexes = step.DependsOnStepIndexes.Distinct().ToList();
            foreach (int dependsOn in step.DependsOnStepIndexes)
            {
                if (dependsOn < 0 || dependsOn >= request.Steps.Count)
                    throw new InvalidDataException($"Step {i} depends on an out-of-range step index {dependsOn}.");
                if (dependsOn >= i)
                    throw new InvalidDataException(
                        $"Step {i} depends on step {dependsOn}, which is not strictly earlier - " +
                        "a step may only depend on an earlier step, so every workflow is a valid acyclic graph by construction.");
            }
        }

        return _store.Create(request);
    }

    public List<WorkflowDto> List() => _store.List();
    public WorkflowDto? Get(string id) => _store.Get(id);
    public bool Delete(string id) => _store.Delete(id);

    public WorkflowRunResult Run(string workflowId, RunWorkflowRequest request)
    {
        WorkflowDto workflow = _store.Get(workflowId) ?? throw new InvalidDataException("Workflow not found.");
        var prepared = PrepareRun(workflow, ValidateRunInput(request.Input));
        return new WorkflowRunResult { WorkflowId = workflowId, CreatedTaskIds = _tasks.CreateWorkflowTasks(prepared).ToList() };
    }

    public sealed record RecoverableRunRequest(string? Nonce, string? Input);
    public sealed record QueueReceipt(string Nonce, string WorkflowId, IReadOnlyList<string> CreatedTaskIds);

    public QueueReceipt RunRecoverable(string workflowId, RecoverableRunRequest request)
    {
        string input = ValidateRunInput(request.Input);
        var identity = CreateIdentity(workflowId, request.Nonce, input);
        // Preserve the receipt even if the user later removes this leaf template.
        var existing = _tasks.GetWorkflowQueueReceipt(identity);
        if (existing is not null) return new QueueReceipt(identity.Nonce, workflowId, existing);
        WorkflowDto workflow = _store.Get(workflowId) ?? throw new InvalidDataException("Workflow not found.");
        // The atomic writer rechecks the nonce before admitting any task.
        return new QueueReceipt(identity.Nonce, workflowId, _tasks.CreateWorkflowTasks(PrepareRun(workflow, input), identity));
    }

    /// <summary>Confirm a queue commit only. A missing receipt never authorizes replay.</summary>
    public QueueReceipt? CheckQueueReceipt(string workflowId, RecoverableRunRequest request)
    {
        var identity = CreateIdentity(workflowId, request.Nonce, ValidateRunInput(request.Input));
        var ids = _tasks.GetWorkflowQueueReceipt(identity);
        return ids is null ? null : new QueueReceipt(identity.Nonce, workflowId, ids);
    }

    private static TaskStore.WorkflowQueueIdentity CreateIdentity(string workflowId, string? nonce, string input)
    {
        if (nonce is not { Length: 32 } || !Guid.TryParseExact(nonce, "N", out Guid parsed)
            || parsed == Guid.Empty || !string.Equals(nonce, parsed.ToString("N"), StringComparison.Ordinal))
            throw new InvalidDataException("A canonical non-zero workflow run nonce is required.");
        if (workflowId is not { Length: 32 } || !Guid.TryParseExact(workflowId, "N", out Guid workflow)
            || !string.Equals(workflowId, workflow.ToString("N"), StringComparison.Ordinal))
            throw new InvalidDataException("A canonical saved workflow revision ID is required.");
        // Throw on invalid UTF-16 rather than allow a lossy input encoding to share a receipt.
        byte[] bytes;
        try { bytes = new UTF8Encoding(false, true).GetBytes(input); }
        catch (EncoderFallbackException ex) { throw new InvalidDataException("Workflow input is not valid Unicode.", ex); }
        return new TaskStore.WorkflowQueueIdentity(nonce, workflowId, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static string ValidateRunInput(string? input)
    {
        input ??= string.Empty;
        if (input.Length > MaximumInputCharacters)
            throw new InvalidDataException($"Workflow input exceeds the {MaximumInputCharacters}-character limit.");
        return input;
    }

    private static TaskStore.WorkflowQueueStep[] PrepareRun(WorkflowDto workflow, string input)
    {
        if (workflow.Steps is not { Count: > 0 and <= MaximumSteps } steps)
            throw new InvalidDataException("The saved workflow does not have a supported step count.");
        var prepared = new TaskStore.WorkflowQueueStep[steps.Count];
        for (int i = 0; i < steps.Count; i++)
        {
            WorkflowStepTemplate step = steps[i];
            if (step is null || string.IsNullOrWhiteSpace(step.Goal) || step.Goal.Length > MaximumGoalCharacters
                || step.DependsOnStepIndexes is null)
                throw new InvalidDataException($"Saved workflow step {i} is invalid.");
            if (!string.IsNullOrWhiteSpace(step.Role) && !AgentWorkerService.CanExecute(step.Role)
                && !AgentWorkerService.RequiresDesktopWorker(step.Role))
                throw new InvalidDataException($"Saved workflow step {i} uses an unsupported role.");
            int[] dependencies = step.DependsOnStepIndexes.Distinct().ToArray();
            if (dependencies.Any(index => index < 0 || index >= i))
                throw new InvalidDataException($"Saved workflow step {i} has an invalid dependency.");

            string goal = ExpandGoal(step.Goal, input);
            if (string.IsNullOrWhiteSpace(goal))
                throw new InvalidDataException($"Expanded workflow step {i} needs a non-empty goal.");
            prepared[i] = new TaskStore.WorkflowQueueStep(goal, step.Role, dependencies);
        }
        return prepared;
    }

    private static string ExpandGoal(string goal, string input)
    {
        const string placeholder = "{{input}}";
        if (input.Length == 0) return goal;
        const int maxExpanded = MaximumGoalCharacters + MaximumInputCharacters;
        long expandedLength = goal.Length;
        for (int offset = 0; ;)
        {
            int next = goal.IndexOf(placeholder, offset, StringComparison.Ordinal);
            if (next < 0) break;
            expandedLength += input.Length - placeholder.Length;
            if (expandedLength > maxExpanded)
                throw new InvalidDataException("Expanded workflow step goal is too large to execute safely.");
            offset = next + placeholder.Length;
        }
        return goal.Replace(placeholder, input, StringComparison.Ordinal);
    }
}