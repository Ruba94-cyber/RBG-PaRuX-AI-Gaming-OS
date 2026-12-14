using System.ComponentModel;
using System.Diagnostics;

namespace PaRuX.Server;

/// <summary>One verified on-disk input lease shared by the dedicated cold/warm campaign.
/// The campaign owns the original reference; an exact retained resident worker can
/// keep the handles until its existing confirmed-stop path finishes.</summary>
internal sealed class DiffusersBenchmarkSnapshot : IDisposable
{
    // Shared only by dedicated cold/warm campaigns. The exclusive campaign
    // writer serializes starting a cold process and handing off its exact pin.
    private static readonly ColdExitGate ColdExits = new();
    private readonly object _gate = new();
    private readonly IDisposable _verified;
    private int _references = 1;
    private bool _campaignClosed;

    private DiffusersBenchmarkSnapshot(IDisposable verified) => _verified = verified;

    internal static Task<DiffusersBenchmarkSnapshot> OpenAsync(CancellationToken ct) =>
        OpenAsync(token => DiffusersZImageLocalSnapshot.OpenVerifiedAsync(ManagedDiffusersImageEngine.ModelRoot, token), ct);

    internal static async Task<DiffusersBenchmarkSnapshot> OpenAsync(
        Func<CancellationToken, Task<IDisposable>> verify, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IDisposable verified = await verify(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return new(verified);
        }
        catch
        {
            verified.Dispose();
            throw;
        }
    }

    internal IDisposable Retain()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_campaignClosed, this);
            _references++;
        }
        return new Reference(this);
    }

    internal static void RequirePriorColdExit() => ColdExits.RequireNoPending();

    internal void HoldUntilColdExit(Process process)
    {
        IDisposable held = Retain();
        _ = ColdExits.Track(
            () => process.WaitForExitAsync(), () => process.HasExited,
            () => { try { process.Dispose(); } finally { held.Dispose(); } });
    }

    /// <summary>At most one exact cold worker may hold a campaign's pin pending
    /// confirmed exit. No watcher starts, kills or reconnects to a process.</summary>
    internal sealed class ColdExitGate
    {
        private readonly object _gate = new();
        private PendingExit? _pending;

        internal void RequireNoPending()
        {
            lock (_gate)
                if (_pending is { } pending && !TryComplete(pending))
                    throw new InvalidOperationException("The previous cold Diffusers process has not been confirmed stopped. No new benchmark was started.");
        }

        internal Task Track(Func<Task> waitForExit, Func<bool> confirmedExit, Action release)
        {
            var pending = new PendingExit(confirmedExit, release);
            lock (_gate)
            {
                if (_pending is not null)
                    throw new InvalidOperationException("A previous cold Diffusers process is already pending exit.");
                _pending = pending;
            }
            return ObserveAsync(waitForExit, pending);
        }

        private async Task ObserveAsync(Func<Task> waitForExit, PendingExit pending)
        {
            try { await waitForExit().ConfigureAwait(false); }
            catch (Exception ex) when (IsObservationFailure(ex)) { return; }
            lock (_gate) TryComplete(pending);
        }

        private bool TryComplete(PendingExit pending)
        {
            if (!ReferenceEquals(_pending, pending)) return true;
            try { if (!pending.ConfirmedExit()) return false; }
            catch (Exception ex) when (IsObservationFailure(ex)) { return false; }
            _pending = null;
            pending.Release();
            return true;
        }

        private static bool IsObservationFailure(Exception ex) =>
            ex is InvalidOperationException or Win32Exception or IOException or NotSupportedException or OperationCanceledException;

        private sealed record PendingExit(Func<bool> ConfirmedExit, Action Release);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_campaignClosed) return;
            _campaignClosed = true;
        }
        Release();
    }

    private void Release()
    {
        bool last;
        lock (_gate) last = --_references == 0;
        if (last) _verified.Dispose();
    }

    private sealed class Reference(DiffusersBenchmarkSnapshot owner) : IDisposable
    {
        private DiffusersBenchmarkSnapshot? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
