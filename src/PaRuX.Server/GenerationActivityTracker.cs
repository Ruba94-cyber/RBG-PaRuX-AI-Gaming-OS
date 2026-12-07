namespace PaRuX.Server;

/// <summary>
/// Observes when the user (or an API client) is generating, without touching any chat streaming code: a middleware
/// calls <see cref="Begin"/> for every generation request. The idle-time calibration needs two facts from it: how long
/// nothing has generated, and the instant a prompt arrives so a running calibration can be cancelled immediately.
/// </summary>
internal sealed class GenerationActivityTracker
{
    private readonly object _gate = new();
    private readonly Func<DateTime> _utcNow;
    private long _lastTicks;
    private int _active;
    private bool _maintenanceActive;

    internal GenerationActivityTracker() : this(() => DateTime.UtcNow) { }

    internal GenerationActivityTracker(Func<DateTime> utcNow)
    {
        _utcNow = utcNow;
        _lastTicks = utcNow().Ticks; // a freshly started Core counts as "just used"
    }

    /// <summary>Raised synchronously on every new generation request (and every external activity touch).</summary>
    internal event Action? Started;

    internal int ActiveRequests => Volatile.Read(ref _active);
    internal DateTime LastActivityUtc => new(Interlocked.Read(ref _lastTicks), DateTimeKind.Utc);

    internal IDisposable Begin()
    {
        if (!TryBegin(out IDisposable? lease))
            throw new InvalidOperationException("A runtime update is in progress; retry the generation request shortly.");
        return lease!;
    }

    /// <summary>Atomically starts tracking a generation unless a runtime maintenance lease is active.</summary>
    internal bool TryBegin(out IDisposable? lease)
    {
        lock (_gate)
        {
            if (_maintenanceActive)
            {
                lease = null;
                return false;
            }
            _active++;
            lease = new Lease(this);
        }
        Touch();
        return true;
    }

    /// <summary>
    /// Reserves the text runtime for a stop/build-pointer transition. The reservation is exclusive
    /// with generation leases and succeeds only when no generation is already active.
    /// </summary>
    internal bool TryBeginMaintenance(out IDisposable? lease)
    {
        lock (_gate)
        {
            if (_maintenanceActive || _active != 0)
            {
                lease = null;
                return false;
            }
            _maintenanceActive = true;
            lease = new MaintenanceLease(this);
        }
        Touch();
        return true;
    }

    private readonly object _mediaJobGate = new();
    private string? _mediaJobOwner;
    private IDisposable? _mediaJobLease;

    /// <summary>
    /// Counts a user's media job (an exclusive lease owned by <c>media:*</c>) as an active generation for its whole run. Media
    /// work does not pass through the chat routes, so live on 2026-12-07 automatic tuning started a 27B probe (18.8 GB RAM)
    /// while Create &gt; Edit was running and the edit was refused by RAM admission. Internal leases (idle release, media
    /// engine optimisation) are not user work and are ignored.
    /// </summary>
    internal void ObserveMediaJobs(MediaExecutionCoordinator coordinator) => coordinator.MediaLeaseChanged += OnMediaLeaseChanged;

    internal void OnMediaLeaseChanged(string owner, bool acquired)
    {
        if (!owner.StartsWith("media:", StringComparison.OrdinalIgnoreCase)) return;
        IDisposable? release = null;
        lock (_mediaJobGate)
        {
            if (acquired)
            {
                release = _mediaJobLease;
                _mediaJobOwner = owner;
                _mediaJobLease = TryBegin(out IDisposable? lease) ? lease : null;
            }
            else if (string.Equals(_mediaJobOwner, owner, StringComparison.OrdinalIgnoreCase))
            {
                release = _mediaJobLease;
                _mediaJobLease = null;
                _mediaJobOwner = null;
            }
        }
        release?.Dispose();
        Touch();
    }

    /// <summary>Records activity seen by another signal (for example a busy GPU sample) and wakes the listeners.</summary>
    internal void Touch()
    {
        Interlocked.Exchange(ref _lastTicks, _utcNow().Ticks);
        try { Started?.Invoke(); } catch { /* a listener must never fail a chat request */ }
    }

    /// <summary>Quiet for at least <paramref name="idleFor"/> and nothing in flight.</summary>
    internal bool IsIdle(TimeSpan idleFor)
    {
        lock (_gate)
            return !_maintenanceActive && _active == 0 && _utcNow() - LastActivityUtc >= idleFor;
    }

    internal static bool IsGenerationRequest(string? method, PathString path)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWithSegments("/v1/messages/count_tokens", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string prefix in GenerationPrefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static readonly string[] GenerationPrefixes =
    {
        "/api/v1/chat/completions", "/v1/chat/completions", "/v1/completions", "/v1/responses", "/v1/messages",
        "/api/chat", "/api/generate", "/api/v1/group-chat"
    };

    private sealed class Lease : IDisposable
    {
        private GenerationActivityTracker? _owner;
        internal Lease(GenerationActivityTracker owner) => _owner = owner;
        public void Dispose()
        {
            GenerationActivityTracker? owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null) return;
            lock (owner._gate)
            {
                owner._active--;
                Interlocked.Exchange(ref owner._lastTicks, owner._utcNow().Ticks); // the idle clock starts when the answer ends
            }
        }
    }

    private sealed class MaintenanceLease : IDisposable
    {
        private GenerationActivityTracker? _owner;
        internal MaintenanceLease(GenerationActivityTracker owner) => _owner = owner;
        public void Dispose()
        {
            GenerationActivityTracker? owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null) return;
            lock (owner._gate)
            {
                owner._maintenanceActive = false;
                Interlocked.Exchange(ref owner._lastTicks, owner._utcNow().Ticks);
            }
        }
    }
}
