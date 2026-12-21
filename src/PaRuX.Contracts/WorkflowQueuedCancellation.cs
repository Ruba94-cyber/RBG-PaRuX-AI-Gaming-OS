using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

internal static class WorkflowQueuedCancellation
{
    internal const string RouteSuffix = "/cancel-queued";
    internal const string CapabilityHeader = "X-PaRuX-Workflow-Cancel-Queued";
    internal const string CapabilityValue = "1";
    internal const int MaximumResponseBytes = 512;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record WorkflowQueuedCancellationRequest(string Nonce, string InputSha256)
{
    internal bool IsValid() => WorkflowStepStatusProjection.IsCanonicalId(Nonce)
        && InputSha256 is { Length: 64 } && InputSha256.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record WorkflowQueuedCancellationReceipt(string Nonce, string WorkflowId,
    int CancelledQueued, int UnchangedSettled, int UnchangedNonterminal)
{
    internal bool IsExact(string nonce, string workflowId, int stepCount) => Nonce == nonce && WorkflowId == workflowId
        && CancelledQueued >= 0 && UnchangedSettled >= 0 && UnchangedNonterminal >= 0
        && (long)CancelledQueued + UnchangedSettled + UnchangedNonterminal == stepCount;
}
