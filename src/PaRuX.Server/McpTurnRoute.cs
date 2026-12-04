namespace PaRuX.Server;

internal sealed class McpRouteChangedException : InvalidOperationException
{
    internal const string ErrorCode = "chat_route_changed";

    internal McpRouteChangedException()
        : base("The chat runtime changed before the MCP prompt could be sent. Retry the request.") { }
}

internal readonly record struct McpRouteSnapshot(string Endpoint, bool UsesExternalProvider, bool ConfiguredChatSelected,
    ExpectedPeerIdentity? RecordedManagedLaunch = null)
{
    public bool Matches(McpRouteSnapshot current) =>
        this with { RecordedManagedLaunch = null } == current with { RecordedManagedLaunch = null }
        && (UsesExternalProvider || RecordedManagedLaunch is null || RecordedManagedLaunch == current.RecordedManagedLaunch);
}

/// <summary>An admitted MCP turn never adopts a different route, including after a tool result.</summary>
internal sealed class McpTurnRoute(McpRouteSnapshot admitted, Func<McpRouteSnapshot> readCurrent)
{
    private int _changed;
    public string Endpoint => admitted.Endpoint;
    public bool UsesExternalProvider => admitted.UsesExternalProvider;

    public bool IsCurrent()
    {
        if (Volatile.Read(ref _changed) != 0) return false;
        if (!admitted.Matches(readCurrent())) Interlocked.Exchange(ref _changed, 1);
        return Volatile.Read(ref _changed) == 0;
    }

    public void RequireCurrent(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent()) throw new McpRouteChangedException();
    }

    public async Task<string> InvokeToolAsync(Func<Task<string>> invoke, CancellationToken ct)
    {
        RequireCurrent(ct);
        string result = await invoke().ConfigureAwait(false);
        RequireCurrent(ct);
        return result;
    }
}
