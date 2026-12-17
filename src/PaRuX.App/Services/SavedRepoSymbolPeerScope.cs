namespace PaRuX.Services;

/// <summary>Exact-file navigation is derived only from matches supplied by the same attested Core.</summary>
internal static class SavedRepoSymbolPeerScope
{
    internal static bool CanUseExactFile(bool sourceWasAttested, WorkflowQueueIdentity? reviewed,
        WorkflowQueueIdentity? current) =>
        sourceWasAttested && reviewed is not null && reviewed == current;
}
