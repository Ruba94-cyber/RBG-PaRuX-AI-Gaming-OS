using System.Collections.Immutable;

namespace PaRuX.Server.Knowledge;

internal interface IArchiveWorkerDuplexLease : IArchiveWorkerLease
{
    Stream Request { get; }
    // Closes only this request writer to signal EOF; does not close the response side.
    Task CompleteRequestAsync(CancellationToken cancellationToken);
}

internal enum ArchiveWorkerLaunchOutcome { Unconfirmed, RefusedCleanly, Transferred }
internal enum ArchiveWorkerSupervisorStatus { Rejected, Discarded, Published, ContainmentUnconfirmed }

internal sealed record ArchiveWorkerSupervisorResult(
    ArchiveWorkerSupervisorStatus Status,
    ArchiveWorkerStatus? WorkerStatus,
    ImmutableArray<ArchiveWorkerText> Records)
{
    // Exact managed ingress only; never transfers a launcher or transport task.
    internal Task? PendingSourceRead { get; init; }
}

/// <summary>
/// Trusted host contract, not a process launcher. One attempt may create at most one contained
/// lease. Calls return tasks promptly; cancellation does not excuse native cleanup. Until the
/// synchronous handoff succeeds the launcher exclusively owns and must clean any lease, including
/// when the handoff is closed or never observed. RefusedCleanly requires confirmed absence/cleanup.
/// An unknown outcome is never treated as a successful teardown. A successful transfer must be
/// followed by Transferred and the launcher must not subsequently use the lease or open another.
/// A real host must provide an independently armed OS lifetime backstop even after transfer:
/// deadline/owner loss must stop the exact contained process without relying on managed cleanup
/// being scheduled. StopAndDisposeAsync must confirm termination/handle cleanup, not just request it.
/// </summary>
internal interface IArchiveWorkerSupervisorLauncher
{
    Task<ArchiveWorkerLaunchOutcome> LaunchAsync(Guid identity, ArchiveWorkerHandoff handoff,
        CancellationToken workCancellation, CancellationToken cleanupDeadline);
}

/// <summary>Atomic ownership transfer: a late or invalid offer keeps ownership with the launcher.</summary>
internal sealed class ArchiveWorkerHandoff(Guid identity, CancellationToken workCancellation)
{
    private readonly object _gate = new();
    private IArchiveWorkerDuplexLease? _lease;
    private bool _closed;

    internal bool TryTransfer(IArchiveWorkerDuplexLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            if (_closed || _lease != null || workCancellation.IsCancellationRequested || lease.Identity != identity)
                return false;
            _lease = lease;
            return true;
        }
    }

    internal IArchiveWorkerDuplexLease? Close()
    {
        lock (_gate)
        {
            _closed = true;
            IArchiveWorkerDuplexLease? lease = _lease;
            _lease = null;
            return lease;
        }
    }
}

/// <summary>
/// Managed single-flight admission only. Does not create a process, establish OS confinement or
/// decide decoder support. Reserves cleanup within one absolute budget, and quarantines an instance
/// whenever the attempt's complete cleanup cannot be proved by that deadline.
/// </summary>
internal sealed class ArchiveWorkerSupervisor
{
    private const int Idle = 0, Busy = 1, Quarantined = 2;
    private static readonly ArchiveWorkerSupervisorResult Rejected = new(ArchiveWorkerSupervisorStatus.Rejected, null, []);
    private static readonly ArchiveWorkerSupervisorResult Discarded = new(ArchiveWorkerSupervisorStatus.Discarded, null, []);
    private static readonly ArchiveWorkerSupervisorResult Unconfirmed =
        new(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, null, []);
    private readonly TimeSpan _budget;
    private readonly TimeSpan _reserve;
    private int _state;

    private sealed class WorkCancellation(CancellationToken deadline, CancellationToken caller) : IDisposable
    {
        private readonly CancellationTokenSource _source = CancellationTokenSource.CreateLinkedTokenSource(deadline, caller);
        private Task? _dispatch;
        private Task? _ingress;
        private Task? _transport;
        private Task? _drain;

        internal CancellationToken Token => _source.Token;
        internal bool IsCancellationRequested => _source.IsCancellationRequested;
        internal void CancelAfter(TimeSpan delay) => _source.CancelAfter(delay);

        internal void SignalTransportFailure()
        {
            // The token becomes cancelled synchronously, but pipe callbacks must
            // not block the supervisor from starting exact-lease cleanup.
            _dispatch = _source.CancelAsync();
            ObserveLateFault(_dispatch);
        }

        internal void TrackIngress(Task sourceRead) => _ingress = sourceRead;
        internal void TrackTransport(Task transport) => _transport = transport;

        private Task Drain => _drain ??= (_dispatch, _transport, _ingress) switch
        {
            (null, null, null) => Task.CompletedTask,
            (null, null, { } ingress) => ingress,
            ({ } dispatch, null, null) => dispatch,
            (null, { } transport, null) => transport,
            _ => Task.WhenAll(_dispatch ?? Task.CompletedTask, _transport ?? Task.CompletedTask,
                _ingress ?? Task.CompletedTask)
        };

        internal async Task<bool> IsDrainedAsync(CancellationToken deadlineToken)
        {
            Task drain = Drain;
            try { await drain.WaitAsync(deadlineToken).ConfigureAwait(false); }
            catch (Exception)
            {
                // A failed operation that ended is settled. A still-running
                // callback or I/O operation retains the retired transport.
            }
            return drain.IsCompleted && !deadlineToken.IsCancellationRequested;
        }

        public void Dispose()
        {
            Task drain = Drain;
            if (drain.IsCompleted)
            {
                _ = drain.Exception;
                _source.Dispose();
            }
            else
            {
                // Quarantined ingress or transport may still hold the token or request.
                // Keep its source alive without blocking the supervisor; the
                // quarantine is permanent even after this disposal runs.
                _ = drain.ContinueWith(static (settled, source) =>
                {
                    _ = settled.Exception;
                    ((CancellationTokenSource)source!).Dispose();
                }, _source, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    internal ArchiveWorkerSupervisor() : this(TimeSpan.FromSeconds(32), TimeSpan.FromSeconds(2)) { }

    internal ArchiveWorkerSupervisor(TimeSpan totalBudget, TimeSpan cleanupReserve)
    {
        if (totalBudget <= TimeSpan.Zero || totalBudget > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(totalBudget));
        if (cleanupReserve <= TimeSpan.Zero || cleanupReserve >= totalBudget || cleanupReserve > TimeSpan.FromSeconds(5))
            throw new ArgumentOutOfRangeException(nameof(cleanupReserve));
        _budget = totalBudget;
        _reserve = cleanupReserve;
    }

    // Existing transport seam: test fixtures or caller-owned stable bytes.
    internal Task<ArchiveWorkerSupervisorResult> RunAsync(IArchiveWorkerSupervisorLauncher launcher,
        ReadOnlyMemory<byte> requestBytes, CancellationToken cancellationToken) =>
        RunCoreAsync(launcher, requestBytes, null, requestBytes.Length, cancellationToken);

    // From a trusted host's already-opened read-only source. The caller owns the
    // stream and must keep it open and not reposition it while reading. A
    // ContainmentUnconfirmed result during ingress does not prove that reading ended;
    // retain the stream unchanged until its exact pending read is known to have settled.
    // Portable ingress binds bytes, not source identity, format safety or containment.
    internal Task<ArchiveWorkerSupervisorResult> RunFromSourceAsync(IArchiveWorkerSupervisorLauncher launcher,
        Stream source, int length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return RunCoreAsync(launcher, default, source, length, cancellationToken);
    }

    private async Task<ArchiveWorkerSupervisorResult> RunCoreAsync(IArchiveWorkerSupervisorLauncher launcher,
        ReadOnlyMemory<byte> requestBytes, Stream? source, int length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        if (length is 0 or > ArchiveWorkerRequest.MaxCompressedBytes || length < 0 ||
            (source is not null && length < ArchiveWorkerRequest.SevenZipSignatureBytes))
            return Rejected;
        int previous = Interlocked.CompareExchange(ref _state, Busy, Idle);
        if (previous != Idle) return previous == Quarantined ? Unconfirmed : Rejected;
        bool safeToRelease = true;
        try
        {
            using var deadline = new CancellationTokenSource(_budget);
            using var work = new WorkCancellation(deadline.Token, cancellationToken);
            work.CancelAfter(_budget - _reserve);
            if (work.IsCancellationRequested) return Discarded;

            if (source is not null)
            {
                if (!source.CanRead || source.CanWrite) return Rejected;
                Task<ReadOnlyMemory<byte>> snapshot = ArchiveWorkerRequest.ReadSourceAsync(source, length, work.Token);
                work.TrackIngress(snapshot);
                try { requestBytes = await snapshot.WaitAsync(work.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                    or UnauthorizedAccessException or OperationCanceledException or NotSupportedException)
                {
                    if (!snapshot.IsCompleted)
                    {
                        try { await snapshot.WaitAsync(deadline.Token).ConfigureAwait(false); }
                        catch (Exception) { ObserveLateFault(snapshot); }
                    }
                    // Without confirmed completion, a late reader may still hold the
                    // input buffer. Don't admit another snapshot on this instance.
                    safeToRelease = snapshot.IsCompleted;
                    if (!safeToRelease) return Unconfirmed with { PendingSourceRead = snapshot };
                    return work.IsCancellationRequested || ex is OperationCanceledException ? Discarded : Rejected;
                }
                if (work.IsCancellationRequested) return Discarded;
            }

            else
            {
                // Capture an admitted memory request before calling the launcher.
                // ReadOnlyMemory can alias a mutable caller buffer; never hash or
                // transmit the caller's subsequent edits as this attempt's input.
                try { requestBytes = SnapshotRequest(requestBytes, work.Token); }
                catch (OperationCanceledException) when (work.IsCancellationRequested) { return Discarded; }
                catch (ObjectDisposedException) { return Rejected; }
            }

            Guid identity = Guid.NewGuid();
            var handoff = new ArchiveWorkerHandoff(identity, work.Token);
            safeToRelease = false; // From launch until the tree is confirmed absent or cleaned.
            Task<ArchiveWorkerLaunchOutcome> launch = BeginLaunch(launcher, identity, handoff, work.Token, deadline.Token);
            ArchiveWorkerLaunchOutcome outcome = await ObserveLaunchAsync(launch, work.Token).ConfigureAwait(false);
            IArchiveWorkerDuplexLease? owned = handoff.Close(); // Closes ownership to any late offer, even on cancellation.
            ArchiveWorkerOutput? output = null;
            bool cleanExit = false, completedWork = false, cleaned = owned == null;
            try
            {
                if (outcome == ArchiveWorkerLaunchOutcome.Transferred && owned is not null &&
                    owned.Identity == identity && !work.IsCancellationRequested)
                {
                    (output, cleanExit) = await ExchangeAsync(owned, requestBytes, work)
                        .ConfigureAwait(false);
                    completedWork = !work.IsCancellationRequested;
                }
            }
            catch (Exception)
            {
                // Transport/launcher diagnostics are not index text. Signal the other
                // pipe operation before cleanup, which still has the original deadline.
                work.SignalTransportFailure();
            }
            finally
            {
                if (owned is not null)
                    cleaned = await ArchiveWorkerAdmission.ConfirmCleanupAsync(owned, identity, stop: !cleanExit, deadline.Token)
                        .ConfigureAwait(false);
            }

            // A previously interrupted launcher may still use the cleanup reserve to prove refusal.
            // The closed handoff means any newly discovered lease is still launcher-owned.
            if (outcome == ArchiveWorkerLaunchOutcome.Unconfirmed)
                outcome = await ObserveLaunchAsync(launch, deadline.Token).ConfigureAwait(false);
            bool transportDrained = await work.IsDrainedAsync(deadline.Token).ConfigureAwait(false);
            safeToRelease = !deadline.IsCancellationRequested && cleaned && transportDrained &&
                (owned is null ? outcome == ArchiveWorkerLaunchOutcome.RefusedCleanly
                    : outcome == ArchiveWorkerLaunchOutcome.Transferred);
            if (!safeToRelease) return Unconfirmed;
            if (!completedWork || !cleanExit || output is null || output.Status == ArchiveWorkerStatus.Failed)
                return Discarded;
            var records = output.Records.ToImmutableArray();
            return cancellationToken.IsCancellationRequested || deadline.IsCancellationRequested ? Discarded :
                new(ArchiveWorkerSupervisorStatus.Published, output.Status, records);
        }
        finally { Volatile.Write(ref _state, safeToRelease ? Idle : Quarantined); }
    }

    private static ReadOnlyMemory<byte> SnapshotRequest(ReadOnlyMemory<byte> source, CancellationToken work)
    {
        work.ThrowIfCancellationRequested();
        byte[] snapshot = new byte[source.Length]; // Length already checked under the single admission gate.
        const int blockBytes = 64 * 1024;
        for (int offset = 0; offset < snapshot.Length;)
        {
            work.ThrowIfCancellationRequested();
            int length = Math.Min(blockBytes, snapshot.Length - offset);
            source.Span.Slice(offset, length).CopyTo(snapshot.AsSpan(offset, length));
            offset += length;
        }
        work.ThrowIfCancellationRequested();
        return snapshot;
    }

    private static async Task<ArchiveWorkerLaunchOutcome> BeginLaunch(IArchiveWorkerSupervisorLauncher launcher,
        Guid identity, ArchiveWorkerHandoff handoff, CancellationToken work, CancellationToken deadline) =>
        await launcher.LaunchAsync(identity, handoff, work, deadline).ConfigureAwait(false);

    private static async Task<ArchiveWorkerLaunchOutcome> ObserveLaunchAsync(
        Task<ArchiveWorkerLaunchOutcome> launch, CancellationToken deadline)
    {
        try { return await launch.WaitAsync(deadline).ConfigureAwait(false); }
        catch (Exception)
        {
            ObserveLateFault(launch);
            return ArchiveWorkerLaunchOutcome.Unconfirmed;
        }
    }

    private static async Task<(ArchiveWorkerOutput? Output, bool CleanExit)> ExchangeAsync(
        IArchiveWorkerDuplexLease lease, ReadOnlyMemory<byte> bytes, WorkCancellation owner)
    {
        CancellationToken work = owner.Token;
        Task send = SendRequestAsync(lease, bytes, work);
        Task<(ArchiveWorkerOutput?, bool)> receive = ArchiveWorkerAdmission.ReadAndConfirmExitAsync(lease, work);
        owner.TrackTransport(Task.WhenAll(send, receive));
        try
        {
            // Read output concurrently with writing the request; neither pipe can hold up the
            // other indefinitely. A failure in either first-completed side aborts the attempt.
            Task first = await Task.WhenAny(send, receive).WaitAsync(work).ConfigureAwait(false);
            await first.WaitAsync(work).ConfigureAwait(false);
            if (ReferenceEquals(first, receive))
            {
                var (output, cleanExit) = await receive.WaitAsync(work).ConfigureAwait(false);
                // A failed terminal response or unsuccessful exit is final, even if the
                // request writer is still blocked. Let the supervisor cancel that writer
                // and start owned cleanup without spending the remaining work budget.
                if (!cleanExit || output is null || output.Status == ArchiveWorkerStatus.Failed)
                    throw new InvalidDataException("Archive worker ended without an admissible response.");
            }
            await send.WaitAsync(work).ConfigureAwait(false);
            return await receive.WaitAsync(work).ConfigureAwait(false);
        }
        finally
        {
            ObserveLateFault(send);
            ObserveLateFault(receive);
        }
    }

    private static async Task SendRequestAsync(IArchiveWorkerDuplexLease lease, ReadOnlyMemory<byte> bytes,
        CancellationToken work)
    {
        work.ThrowIfCancellationRequested();
        Stream input = lease.Request;
        if (!input.CanWrite || input.CanRead) throw new InvalidDataException("Invalid archive worker input pipe.");
        await ArchiveWorkerRequest.WriteAsync(input, bytes, work).ConfigureAwait(false);
        work.ThrowIfCancellationRequested();
        await lease.CompleteRequestAsync(work).ConfigureAwait(false);
    }

    private static void ObserveLateFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
