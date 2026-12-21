namespace PaRuX.Server;

/// <summary>
/// Process-wide writer-priority reader/writer authority for PaRuX GPU residency.
///
/// Text inference uses shared read leases, preserving llama.cpp continuous batching and independent
/// concurrent chat turns. Image/video/Engine Race uses an exclusive media writer lease because a
/// media runtime transition releases text GPU residency and two media renderers cannot safely share
/// the workstation GPU. As soon as a media writer queues, new text readers wait; already-admitted
/// text responses drain naturally, then exactly one media writer runs. This prevents both text
/// starvation of media and media truncation of already-streaming text.
/// </summary>
public sealed class MediaExecutionCoordinator
{
    public static MediaExecutionCoordinator Current { get; } = new();

    private static readonly AsyncLocal<ContextScope?> CurrentScope = new();

    internal sealed class ContextScope
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<MediaExecutionCoordinator, int> Readers = new();
        public readonly System.Collections.Concurrent.ConcurrentDictionary<MediaExecutionCoordinator, int> Parked = new();
    }

    private sealed class ScopeDisposable : IDisposable
    {
        private readonly ContextScope? _previous;
        public ScopeDisposable(ContextScope? previous) => _previous = previous;
        public void Dispose() => CurrentScope.Value = _previous;
    }

    public static IDisposable EnterContextScope()
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = new ContextScope();
        return new ScopeDisposable(previous);
    }

    /// <summary>
    /// Returns the number of text reader leases owned by the current async context scope.
    /// This lets callers that already hold the exclusive writer distinguish between readers that
    /// belong to this same async flow (safe to ignore) and external readers (must drain to zero).
    /// </summary>
    public static int ContextOwnedReaders
    {
        get { lock (Current._gate) return Current.ReadersInScope(CurrentScope.Value); }
    }

    private int ReadersInScope(ContextScope? scope) =>
        scope != null && scope.Readers.TryGetValue(this, out int count) ? count : 0;

    private void ChangeScopeReaders(ContextScope? scope, int delta)
    {
        if (scope != null) scope.Readers[this] = ReadersInScope(scope) + delta;
    }

    // A request has not started generation when it prepares a model. Release its reservation
    // while queuing a writer, otherwise two requests upgrading simultaneously deadlock.
    // Never suspend multiple readers: those may be sibling generations in an inherited context.
    private int ParkReader(ContextScope? scope)
    {
        int readers = ReadersInScope(scope);
        if (readers > 1) throw new InvalidOperationException("Model preparation requires its own request context, not a context shared by multiple text readers.");
        _activeText -= readers;
        ChangeScopeReaders(scope, -readers);
        if (scope != null) scope.Parked[this] = scope.Parked.GetValueOrDefault(this) + readers;
        return readers;
    }

    private void RestoreReader(ContextScope? scope, int count)
    {
        if (scope == null) return;
        int restore = Math.Min(count, scope.Parked.GetValueOrDefault(this));
        scope.Parked[this] = scope.Parked.GetValueOrDefault(this) - restore;
        _activeText += restore;
        ChangeScopeReaders(scope, restore);
    }

    private readonly object _gate = new();
    private Lease? _activeMediaLease;
    private bool _mediaQuarantined;
    private bool _quarantinedOwnerReleased;
    private DateTime? _activeMediaSinceUtc;
    private int _waitingMedia;
    private long _foregroundWriterArrival;
    private int _activeText;
    private TaskCompletionSource<bool> _stateChanged = NewSignal();

    internal MediaExecutionCoordinator() { }

    private long _mediaTransition;
    private long _lastTrackedMediaTransition;
    private Func<bool>? _completedExplicitStartProof;
    private Func<Func<bool>?>? _capturePassiveAssistantDrain;
    private Func<bool>? _completedAssistantDrainProof;

    // The production capture is a managed-reference/version read only. It
    // must not take process gates, read files, or probe a native listener here.
    internal void RegisterPassiveAssistantDrainCapture(Func<Func<bool>?> capture)
    {
        lock (_gate)
        {
            _capturePassiveAssistantDrain = capture;
            _completedAssistantDrainProof = null;
        }
    }

    internal Func<bool>? ReadPassiveAssistantDrainProof(long transition)
    {
        lock (_gate) return transition == _lastTrackedMediaTransition ? _completedAssistantDrainProof : null;
    }


    private long NextMediaTransition(string owner)
    {
        long transition = ++_mediaTransition;
        if (MediaIdleReleaseService.TracksJob(owner))
        {
            _lastTrackedMediaTransition = transition;
            _completedExplicitStartProof = null;
            _completedAssistantDrainProof = null;
        }
        return transition;
    }
    /// <summary>Notifies outside the gate; the sequence is assigned under the gate so observers can discard late callbacks.</summary>
    internal event Action<string, bool, long>? MediaLeaseChanged;

    private void RaiseMediaLeaseChanged(string owner, bool acquired, long transition)
    {
        if (MediaLeaseChanged is not { } observers) return;
        // A failed observation cannot suppress the same transition for the
        // independent idle-release and generation-activity observers.
        foreach (var observe in Delegate.EnumerateInvocationList(observers))
        {
            try { observe(owner, acquired, transition); }
            catch (Exception) { /* an observer must never break GPU arbitration */ }
        }
    }

    public async ValueTask<Lease> AcquireAsync(string owner, CancellationToken cancellationToken)
    {
        string normalized = ValidateOwner(owner);
        ContextScope? scope = CurrentScope.Value;
        int parked;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfMediaQuarantined();
            parked = ParkReader(scope);
            _waitingMedia++;
            _foregroundWriterArrival++;
            SignalStateChangedUnderLock();
        }

        bool acquired = false;
        Lease? granted = null;
        long transition = 0;
        try
        {
            while (granted == null)
            {
                Task signal;
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfMediaQuarantined();
                    if (_activeMediaLease == null && _activeText == 0)
                    {
                        var lease = new Lease(this, normalized, LeaseKind.Media, scope, parked);
                        _waitingMedia--;
                        _activeMediaLease = lease;
                        _activeMediaSinceUtc = DateTime.UtcNow;
                        acquired = true;
                        transition = NextMediaTransition(normalized);
                        SignalStateChangedUnderLock();
                        granted = lease;
                        break;
                    }
                    signal = _stateChanged.Task;
                }
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            RaiseMediaLeaseChanged(normalized, true, transition);
            return granted!;
        }
        finally
        {
            if (!acquired)
            {
                lock (_gate)
                {
                    _waitingMedia = Math.Max(0, _waitingMedia - 1);
                    // A cancelled request must dispose its parked reader. Restoring it here
                    // could introduce a reader underneath another request's active writer.
                    SignalStateChangedUnderLock();
                }
            }
        }
    }

    /// <summary>
    /// Attempts to reserve the GPU for a short runtime maintenance transition. Unlike a queued
    /// media job, maintenance fails immediately when any text/media work is active or queued, so
    /// an installer never overtakes an Engine Race or generation request.
    /// </summary>
    internal bool TryAcquireMaintenance(string owner, out Lease? lease)
    {
        string normalized = ValidateOwner(owner);
        lock (_gate)
        {
            if (!IsDrainedUnderLock())
            {
                lease = null;
                return false;
            }

            lease = new Lease(this, normalized, LeaseKind.Media);
            _activeMediaLease = lease;
            _activeMediaSinceUtc = DateTime.UtcNow;
            SignalStateChangedUnderLock();
            return true;
        }
    }

    internal long CapturePrewarmActivityStamp()
    {
        lock (_gate) return _lastTrackedMediaTransition;
    }

    internal bool TryAcquirePrewarmExpiry(long capturedStamp, out Lease? lease)
    {
        lock (_gate)
        {
            if (_mediaQuarantined || capturedStamp != _lastTrackedMediaTransition)
            {
                lease = null;
                return false;
            }

            return TryAcquireMaintenance("media-prewarm:expire", out lease);
        }
    }

    private bool IsDrainedUnderLock() => _activeMediaLease is null && _activeText == 0 && _waitingMedia == 0;

    internal sealed record IdleReleaseDrain(IdleReleaseAdmission? Refusal,
        Task? Activity = null, Func<(IdleReleaseAdmission Outcome, Lease? Lease)>? AdmitAfterQuietInterval = null);

    // Observe actual drain without acquiring capacity or entering the writer queue.
    internal async Task<IdleReleaseDrain> WaitForIdleReleaseDrainAsync(long endedTransition, CancellationToken ct)
    {
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_mediaQuarantined) return new(IdleReleaseAdmission.Quarantined);
                if (endedTransition <= 0 || _lastTrackedMediaTransition != endedTransition)
                    return new(IdleReleaseAdmission.Superseded);
                signal = _stateChanged.Task;
                if (IsDrainedUnderLock())
                    return new(null, signal, () =>
                    {
                        lock (_gate)
                        {
                            if (_mediaQuarantined) return (IdleReleaseAdmission.Quarantined, null);
                            if (endedTransition != _lastTrackedMediaTransition)
                                return (IdleReleaseAdmission.Superseded, null);
                            // Even completed activity within the renewed interval invalidates
                            // the original quiescence. Taking our own lease consumes the stamp.
                            if (!ReferenceEquals(signal, _stateChanged.Task))
                                return (IdleReleaseAdmission.Busy, null);
                            return TryAcquireIdleRelease(endedTransition);
                        }
                    });
            }
            await signal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    // A latch rather than a live count: a writer that queues and cancels
    // must not make an older passive assistant admission current again.
    internal bool OwnsIdleAssistantPhase(Lease lease, long endedTransition, long initialWriterArrival)
    {
        lock (_gate)
            return ReferenceEquals(_activeMediaLease, lease) && ReferenceEquals(lease.Coordinator, this)
                && lease.IdleAssistantWriterArrival == initialWriterArrival
                && _foregroundWriterArrival == initialWriterArrival && !_mediaQuarantined
                && endedTransition > 0 && _lastTrackedMediaTransition == endedTransition;
    }

    internal enum IdleReleaseAdmission { Acquired, Busy, Superseded, Quarantined }

    internal (IdleReleaseAdmission Outcome, Lease? Lease) TryAcquireIdleRelease(long endedTransition)
    {
        lock (_gate)
        {
            // Validate both observations under the same gate as writer admission. A new
            // job may finish before its asynchronous observers see either transition.
            if (_mediaQuarantined) return (IdleReleaseAdmission.Quarantined, null);
            if (endedTransition <= 0 || endedTransition != _lastTrackedMediaTransition)
                return (IdleReleaseAdmission.Superseded, null);

            // Monitor locks are reentrant; keep the freshness checks and lease admission atomic.
            if (!TryAcquireMaintenance("media-idle:release", out Lease? lease) || lease is null)
                return (IdleReleaseAdmission.Busy, null);
            lease.IdleAssistantWriterArrival = _foregroundWriterArrival;
            return (IdleReleaseAdmission.Acquired, lease);
        }
    }

    public async ValueTask<Lease> AcquireTextAsync(string owner, CancellationToken cancellationToken)
    {
        string normalized = ValidateOwner(owner);
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfMediaQuarantined();
                if (_activeMediaLease == null && _waitingMedia == 0)
                {
                    _activeText++;
                    ChangeScopeReaders(CurrentScope.Value, 1);
                    SignalStateChangedUnderLock();
                    return new Lease(this, normalized, LeaseKind.Text, CurrentScope.Value);
                }
                signal = _stateChanged.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task WaitForMediaAvailabilityAsync(CancellationToken cancellationToken)
    {
        ContextScope? scope = CurrentScope.Value;
        int parked;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfMediaQuarantined();
            if (_activeMediaLease == null && _waitingMedia == 0) return;
            parked = ParkReader(scope);
            SignalStateChangedUnderLock();
        }
        try
        {
            while (true)
            {
                Task signal;
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfMediaQuarantined();
                    if (_activeMediaLease == null && _waitingMedia == 0)
                    {
                        RestoreReader(scope, parked);
                        parked = 0;
                        return;
                    }
                    signal = _stateChanged.Task;
                }
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate) { SignalStateChangedUnderLock(); }
        }
    }

    public Status Snapshot()
    {
        lock (_gate)
        {
            return new Status(
                _activeMediaLease?.Name,
                _activeMediaSinceUtc,
                _waitingMedia,
                _activeText);
        }
    }

    internal Action? ObserveOwnedMediaReplacement(Lease lease)
    {
        lock (_gate)
        {
            if (_mediaQuarantined || _lastTrackedMediaTransition <= 0 ||
                !ReferenceEquals(_activeMediaLease, lease) || !ReferenceEquals(lease.Coordinator, this) ||
                (lease.Name != MediaIdleReleaseService.ExplicitMediaStartWriter &&
                 !lease.Name.StartsWith(MediaIdleReleaseService.MediaRoleTransitionPrefix, StringComparison.Ordinal)))
                return null;

            long predecessor = _lastTrackedMediaTransition;
            return () =>
            {
                lock (_gate)
                    if (!_mediaQuarantined && predecessor == _lastTrackedMediaTransition &&
                        ReferenceEquals(_activeMediaLease, lease) && ReferenceEquals(lease.Coordinator, this))
                        lease.ReplacedMediaPredecessor = predecessor;
            };
        }
    }

    internal void MarkExplicitMediaStartCompleted(Lease lease, Func<bool> proof, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!ct.IsCancellationRequested && !_mediaQuarantined
                && ReferenceEquals(_activeMediaLease, lease) && ReferenceEquals(lease.Coordinator, this)
                && lease.Name == MediaIdleReleaseService.ExplicitMediaStartWriter)
                lease.ExplicitMediaIdleProof = proof;
        }
    }

    internal Func<bool>? ReadExplicitMediaStartProof(long transition)
    {
        lock (_gate) return transition == _lastTrackedMediaTransition ? _completedExplicitStartProof : null;
    }

    internal bool IsCurrentMediaWriter(Lease? lease, string ownerPrefix)
    {
        if (lease == null) return false;

        // Owner labels are used for diagnostics, not authority. Check the exact
        // live object and disposal state under the same gate as grant/release.
        lock (_gate)
            return ReferenceEquals(_activeMediaLease, lease)
                && ReferenceEquals(lease.Coordinator, this)
                && lease.Name.StartsWith(ownerPrefix, StringComparison.Ordinal);
    }

    // A worker whose exit cannot be confirmed may still own the GPU. Keep the exact
    // writer reservation until the session independently confirms exit and protocol drain.
    internal void QuarantineMediaWriter(Lease lease)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_activeMediaLease, lease))
                throw new InvalidOperationException("The resident worker does not own the active GPU lease.");
            _mediaQuarantined = true;
            SignalStateChangedUnderLock();
        }
    }

    internal bool RecoverQuarantinedMediaWriter(Lease lease)
    {
        bool completeDeferredRelease;
        lock (_gate)
        {
            if (!_mediaQuarantined || !ReferenceEquals(_activeMediaLease, lease)) return false;
            _mediaQuarantined = false;
            completeDeferredRelease = _quarantinedOwnerReleased;
            _quarantinedOwnerReleased = false;
            SignalStateChangedUnderLock();
        }

        // If the original scope already disposed, complete the same release; a
        // live scope still owns its writer and remains responsible for disposal.
        if (completeDeferredRelease) lease.CompleteDeferredRelease(this);
        return true;
    }

    private void ThrowIfMediaQuarantined()
    {
        if (_mediaQuarantined)
            throw new InvalidOperationException("GPU execution is blocked because a resident media worker could not be confirmed stopped. Close PaRuX and verify the worker has exited before restarting.");
    }

    private void Release(Lease lease, ContextScope? scope, int parked)
    {
        long mediaReleased = 0;
        string observationOwner = lease.Name;
        try { ReleaseCore(lease, scope, parked, ref mediaReleased, ref observationOwner); }
        finally { if (mediaReleased != 0) RaiseMediaLeaseChanged(observationOwner, false, mediaReleased); }
    }

    private void ReleaseCore(Lease lease, ContextScope? scope, int parked, ref long mediaReleased, ref string observationOwner)
    {
        lock (_gate)
        {
            if (lease.Kind == LeaseKind.Media)
            {
                if (!ReferenceEquals(_activeMediaLease, lease)) return;
                if (_mediaQuarantined)
                {
                    _quarantinedOwnerReleased = true;
                    return;
                }
                Func<bool>? explicitProof = lease.ExplicitMediaIdleProof;
                if (explicitProof is not null)
                    observationOwner = MediaIdleReleaseService.ExplicitMediaStartCompleted;
                else if (lease.ReplacedMediaPredecessor is > 0 &&
                    lease.ReplacedMediaPredecessor == _lastTrackedMediaTransition)
                    observationOwner = MediaIdleReleaseService.OwnedMediaRuntimeReplaced;

                Func<bool>? drainedAssistant = null;
                bool observeAssistant = MediaIdleReleaseService.TracksJob(observationOwner)
                    && observationOwner != MediaIdleReleaseService.OwnedMediaRuntimeReplaced;
                if (observeAssistant)
                {
                    // Capture while this exact writer still owns admission. Its
                    // later observer may run after a new foreground launch.
                    try { drainedAssistant = _capturePassiveAssistantDrain?.Invoke(); }
                    catch (Exception ex) when (MediaIdleReleaseService.IsObservationFailure(ex)) { }
                }
                _activeMediaLease = null;
                _activeMediaSinceUtc = null;
                RestoreReader(scope, parked);
                mediaReleased = NextMediaTransition(observationOwner);
                if (observeAssistant)
                    _completedAssistantDrainProof = drainedAssistant;
                if (explicitProof is not null)
                    _completedExplicitStartProof = explicitProof;
            }
            else
            {
                if (scope != null && scope.Parked.GetValueOrDefault(this) > 0)
                    scope.Parked[this]--;
                else
                {
                    _activeText = Math.Max(0, _activeText - 1);
                    ChangeScopeReaders(scope, -1);
                }
            }
            SignalStateChangedUnderLock();
        }
    }

    private static string ValidateOwner(string? owner)
    {
        string normalized = (owner ?? string.Empty).Trim();
        if (normalized.Length is < 1 or > 160 || normalized.Any(char.IsControl))
            throw new ArgumentException("GPU execution owner must be 1-160 printable characters.", nameof(owner));
        return normalized;
    }

    private void SignalStateChangedUnderLock()
    {
        TaskCompletionSource<bool> prior = _stateChanged;
        _stateChanged = NewSignal();
        prior.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal enum LeaseKind { Text, Media }

    public sealed class Lease : IAsyncDisposable, IDisposable
    {
        private MediaExecutionCoordinator? _owner;
        private readonly string _name;
        private readonly LeaseKind _kind;
        private readonly ContextScope? _scope;
        private readonly int _parked;

        internal Lease(MediaExecutionCoordinator owner, string name, LeaseKind kind, ContextScope? scope = null, int parked = 0)
        {
            _owner = owner;
            _name = name;
            _kind = kind;
            _scope = scope;
            _parked = parked;
        }

        internal MediaExecutionCoordinator? Coordinator => Volatile.Read(ref _owner);
        internal string Name => _name;
        internal LeaseKind Kind => _kind;
        // Written only by the coordinator under the gate, before disposal
        // changes observation state. The original authority label is unchanged.
        internal Func<bool>? ExplicitMediaIdleProof { get; set; }
        internal long? ReplacedMediaPredecessor { get; set; }
        internal long? IdleAssistantWriterArrival { get; set; }


        internal void CompleteDeferredRelease(MediaExecutionCoordinator coordinator) =>
            coordinator.Release(this, _scope, _parked);

        public void Dispose()
        {
            MediaExecutionCoordinator? owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(this, _scope, _parked);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed record Status(
        string? ActiveOwner,
        DateTime? ActiveSinceUtc,
        int Waiting,
        int ActiveTextReaders);
}
