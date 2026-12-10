using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>At most one passive owner-armed watch. Only an explicit matching Core end changes the mapping.</summary>
internal sealed class ManualGamePadSessionTracker : IAsyncDisposable
{
    private readonly Func<ManualGamePadSessionIdentity, CancellationToken, Task<ManualGamePadSessionStatus?>> _observe;
    private readonly Func<bool> _armed;
    private readonly Func<bool> _mayBegin;
    private readonly Func<ManualGamePadSessionReceipt, Task> _apply;
    private readonly Func<Task> _restoreDefault;
    private readonly Func<CancellationToken, Task> _wait;
    private readonly TimeSpan _observationTimeout;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private ManualGamePadSessionFence? _fence;
    private ManualGamePadSessionReceipt? _activeReceipt;
    private bool _requiresOwnerRebind;
    private Guid _coreEpoch;
    private CancellationTokenSource? _watch;
    private Task? _watchTask;
    private bool _disposed;

    internal ManualGamePadSessionTracker(
        Func<ManualGamePadSessionIdentity, CancellationToken, Task<ManualGamePadSessionStatus?>> observe,
        Func<bool> armed, Func<ManualGamePadSessionReceipt, Task> apply, Func<Task> restoreDefault,
        Func<CancellationToken, Task>? wait = null, TimeSpan? observationTimeout = null, Func<bool>? mayBegin = null)
    {
        _observe = observe; _armed = armed; _apply = apply; _restoreDefault = restoreDefault;
        _mayBegin = mayBegin ?? (() => true);
        _observationTimeout = observationTimeout ?? TimeSpan.FromSeconds(4);
        _wait = wait ?? (ct => Task.Delay(TimeSpan.FromSeconds(2), ct));
    }

    internal async Task<bool> BeginAsync(ManualGamePadSessionReceipt receipt, CancellationToken admission = default)
    {
        if (receipt.Identity is not { CoreEpoch: var epoch, GameId.Length: 32, Version: > 0 } identity ||
            epoch == Guid.Empty || !Guid.TryParseExact(identity.GameId, "N", out var id) || id == Guid.Empty ||
            string.IsNullOrWhiteSpace(receipt.TitleKey) || receipt.TitleKey.Length > 256) return false;
        await _serial.WaitAsync(admission).ConfigureAwait(false);
        try
        {
            if (_disposed || !_armed()) return false;
            bool sameSession = _fence?.Active == identity;
            if (sameSession && _activeReceipt != receipt) return false;
            if (sameSession && !_requiresOwnerRebind) return true;
            if (!_mayBegin()) return false;
            // Verify the receipt against the currently authenticated, running
            // Core before even replacing a tracker from another lifetime.
            var status = await ObserveAsync(identity, admission).ConfigureAwait(false);
            if (status is not { State: ManualGamePadSessionStates.Active } || status.Identity != identity || !_armed() || !_mayBegin())
                return false;
            admission.ThrowIfCancellationRequested();
            if (_fence is null || _coreEpoch != epoch)
            {
                _coreEpoch = epoch;
                _fence = new ManualGamePadSessionFence(epoch);
            }
            if (!sameSession && !_fence.TryStart(identity)) return false;
            _activeReceipt = receipt;
            _requiresOwnerRebind = false;
            CancelLocked();
            try { await _apply(receipt).ConfigureAwait(false); }
            catch (Exception) { /* A callback can fail after a mapping applied; keep the exact exit watch. */ }
            if (!_armed()) return false;
            var watch = new CancellationTokenSource(TimeSpan.FromHours(24));
            _watch = watch;
            _watchTask = WatchAsync(identity, watch);
            return true;
        }
        finally { _serial.Release(); }
    }

    private async Task WatchAsync(ManualGamePadSessionIdentity identity, CancellationTokenSource watch)
    {
        CancellationToken token = watch.Token;
        try
        {
            while (_armed())
            {
                await _wait(token).ConfigureAwait(false);
                var status = await ObserveAsync(identity, token).ConfigureAwait(false);
                if (status?.Identity != identity) continue; // transport errors/foreign replies are never termination proof
                if (status.State == ManualGamePadSessionStates.Unknown) return;
                if (status.State != ManualGamePadSessionStates.Ended) continue;
                await _serial.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(_watch, watch) && !_disposed && _armed() && _fence?.TryStop(identity) == true)
                        await _restoreDefault().ConfigureAwait(false);
                }
                finally { _serial.Release(); }
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* A failed optional observation is never treated as evidence of exit. */ }
        finally
        {
            await _serial.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_watch, watch)) _watch = null;
                watch.Dispose();
            }
            finally { _serial.Release(); }
        }
    }

    private async Task<ManualGamePadSessionStatus?> ObserveAsync(ManualGamePadSessionIdentity identity, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_observationTimeout);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var status = await _observe(identity, deadline.Token).ConfigureAwait(false);
            // Cancellation is cooperative. A late successful reply is not fresh
            // evidence for either applying or restoring a controller mapping.
            deadline.Token.ThrowIfCancellationRequested();
            return status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    /// <summary>Serialize an explicit owner change with both automatic mapping operations.</summary>
    internal async Task<T> RunOwnerActionAsync<T>(Func<Task<T>> action, Func<bool>? discardWatch = null,
        Func<T, bool>? discardWatchAfter = null)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (discardWatch?.Invoke() == true) DisarmLocked();
            T result = await action().ConfigureAwait(false);
            if (discardWatchAfter?.Invoke(result) == true) DisarmLocked();
            return result;
        }
        finally { _serial.Release(); }
    }

    private void DisarmLocked()
    {
        // Keep the high-water fence. If the owner later arms another pad
        // session while this exact game still runs, require fresh Core proof.
        _requiresOwnerRebind = _fence?.Active is not null;
        CancelLocked();
    }

    private void CancelLocked()
    {
        var previous = _watch;
        _watch = null;
        previous?.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        await _serial.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; CancelLocked(); pending = _watchTask; }
        finally { _serial.Release(); }
        if (pending is not null) await pending.ConfigureAwait(false);
    }
}
