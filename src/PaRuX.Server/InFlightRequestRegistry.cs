namespace PaRuX.Server;

/// <summary>
/// Cancellation scopes for work that a revocable authority admitted: a request authenticated by one API key, or
/// an outbound call made under the remote-provider or cloud-fallback opt-in. Admission registers a lease in a scope.
/// Revoking the authority cancels every lease still in that scope, so work that started before the revocation stops
/// instead of running on under a credential or consent the user has withdrawn.
///
/// Revocation cancels; it never authorizes. A caller must check its authority again after <see cref="Begin"/>, so a
/// request admitted just before a revocation cannot slip past it. Cancellation dispatches synchronously without
/// the registry gate, so callback cleanup does not hold up admission for other requests.
/// </summary>
public sealed class InFlightRequestRegistry
{
    /// <summary>Outbound calls made to a non-local target while the user's remote-provider opt-in is on.</summary>
    public const string RemoteProviderScope = "remote-provider";

    /// <summary>The cloud-fallback credential check. No inference is ever sent through this scope.</summary>
    public const string CloudFallbackScope = "cloud-fallback";

    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<InFlightRequestLease>> _scopes = new(StringComparer.Ordinal);

    /// <summary>
    /// The process-wide registry. Singletons and static probe paths share it, so a revocation reaches every caller
    /// that admitted work. Tests create their own instances to stay isolated.
    /// </summary>
    public static InFlightRequestRegistry Shared { get; } = new();

    /// <summary>Scope of the requests one API key authenticated.</summary>
    public static string ApiKeyScope(string keyId) => "apikey:" + keyId;

    /// <summary>
    /// Admits one unit of work into <paramref name="scope"/>. The lease's token is cancelled when the scope is revoked
    /// or when <paramref name="requestToken"/> fires, whichever happens first. Dispose the lease when the work ends.
    /// </summary>
    public InFlightRequestLease Begin(string scope, CancellationToken requestToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var lease = new InFlightRequestLease(this, scope, requestToken);
        lock (_gate)
        {
            if (!_scopes.TryGetValue(scope, out HashSet<InFlightRequestLease>? leases))
                _scopes[scope] = leases = new HashSet<InFlightRequestLease>();
            leases.Add(lease);
        }
        return lease;
    }

    /// <summary>Cancels every lease in <paramref name="scope"/> and forgets it. Returns how many were cancelled.</summary>
    public int Cancel(string scope) => Detach(scope)?.Dispatch() ?? 0;

    // Authorization owners can reserve withdrawal atomically with a policy
    // change, then signal only the detached requests outside their locks.
    internal DeferredRevocation? Detach(string scope)
    {
        lock (_gate)
        {
            if (!_scopes.Remove(scope, out HashSet<InFlightRequestLease>? leases)) return null;
            foreach (var lease in leases) lease.ReserveRevocation();
            return new DeferredRevocation(this, leases);
        }
    }

    internal sealed class DeferredRevocation(InFlightRequestRegistry registry,
        HashSet<InFlightRequestLease> leases)
    {
        private HashSet<InFlightRequestLease>? _leases = leases;

        internal int Dispatch()
        {
            HashSet<InFlightRequestLease>? detached = Interlocked.Exchange(ref _leases, null);
            if (detached is null) return 0;
            foreach (var lease in detached)
            {
                try { lease.SignalRevocation(); }
                catch (AggregateException)
                {
                    // A request callback cannot stop delivery to other withdrawn
                    // requests or prevent the caller from recording the change.
                }
                finally
                {
                    lock (registry._gate) lease.FinishRevocation();
                }
            }
            return detached.Count;
        }
    }

    /// <summary>How many leases are still admitted in <paramref name="scope"/>.</summary>
    public int ActiveCount(string scope)
    {
        lock (_gate)
            return _scopes.TryGetValue(scope, out HashSet<InFlightRequestLease>? leases) ? leases.Count : 0;
    }

    internal void Release(InFlightRequestLease lease)
    {
        lock (_gate)
        {
            if (_scopes.TryGetValue(lease.Scope, out HashSet<InFlightRequestLease>? leases))
            {
                leases.Remove(lease);
                if (leases.Count == 0) _scopes.Remove(lease.Scope);
            }
            lease.Close();
        }
    }
}

/// <summary>One admitted unit of in-flight work. Dispose it when the work completes, whether or not it was cancelled.</summary>
public sealed class InFlightRequestLease : IDisposable
{
    private readonly InFlightRequestRegistry _registry;
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _token;
    private bool _revocationPending;
    private bool _closed;

    internal InFlightRequestLease(InFlightRequestRegistry registry, string scope, CancellationToken requestToken)
    {
        _registry = registry;
        Scope = scope;
        _source = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        _token = _source.Token;
    }

    public string Scope { get; }

    /// <summary>Cancelled when the request aborts or the scope is revoked.</summary>
    public CancellationToken Token => _token;

    public void Dispose() => _registry.Release(this);

    // Reservation and completion use the registry gate, but arbitrary
    // request cancellation callbacks never run while a registry lock is held.
    internal void ReserveRevocation() => _revocationPending = true;

    internal void SignalRevocation() => _source.Cancel();

    internal void FinishRevocation()
    {
        _revocationPending = false;
        if (_closed) _source.Dispose();
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        if (!_revocationPending) _source.Dispose();
    }
}
