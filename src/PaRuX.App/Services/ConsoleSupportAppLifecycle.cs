using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Orders a Console session's support-app requests; only Core decides which processes it owns.</summary>
internal sealed class ConsoleSupportAppLifecycle(Action<string> log)
{
    private readonly object _gate = new();
    private Session? _active;

    public Session? TryBegin(Func<CancellationToken, Task<bool>> preflight, Func<Task> start, Func<Task<bool>> stop)
    {
        lock (_gate)
        {
            if (_active is not null) return null;
            return _active = new Session(this, preflight, start, stop, log);
        }
    }

    // Core reports Stopped even if the exact PID has already exited. The broad name-based
    // "Running" probe is not proof of exact absence after Core reported NotStopped.
    internal static bool IsStopConfirmed(SupportAppStatus status) =>
        !status.Damaged && status.LastRun?.All(result => result.Outcome == SupportAppOutcome.Stopped) == true;

    internal static async Task<SupportAppStatus> RetryStopIfTransportUncertainAsync(
        Func<Task<SupportAppStatus>> request)
    {
        try { return await request().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            // Callers capture one exact session ID. Core remembers stopped sessions
            // and cannot apply a repeated request to a different Console session.
            return await request().ConfigureAwait(false);
        }
    }

    private void Release(Session session)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, session)) return;
            // Keep local ordering, but do not permanently disable support apps when
            // Core quarantines an unresolved exit. Exact ownership remains in Core.
            _active = null;
        }
    }

    internal sealed class Session
    {
        private readonly ConsoleSupportAppLifecycle _owner;
        private readonly Func<Task<bool>> _stop;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _beforeDispatch = new();
        private readonly object _endGate = new();
        private readonly Task _startup;
        private Task<bool>? _earlyEnding;
        private Task<bool>? _finalEnding;
        private bool _startDispatched;

        internal Session(ConsoleSupportAppLifecycle owner, Func<CancellationToken, Task<bool>> preflight,
            Func<Task> start, Func<Task<bool>> stop, Action<string> log)
        {
            _owner = owner;
            _stop = stop;
            _log = log;
            _startup = RunStartAsync(preflight, start);
        }

        public Task EndAsync(bool retryUnconfirmedEarlyStop = false)
        {
            lock (_endGate) return _finalEnding ??= RunFinalEndAsync(_earlyEnding, retryUnconfirmedEarlyStop);
        }

        private async Task<bool> RunFinalEndAsync(Task<bool>? early, bool retryUnconfirmedEarlyStop)
        {
            if (early is null) return await RunEndAsync(releaseOnFailure: true).ConfigureAwait(false);
            if (await early.ConfigureAwait(false)) return true;
            if (retryUnconfirmedEarlyStop)
            {
                // A verified Console exit can retry that exact session once.
                return await RunEndAsync(releaseOnFailure: true).ConfigureAwait(false);
            }
            Release();
            return false;
        }

        // A confirmed Desktop replacement is an early release, not a fully ended
        // Playnite session. Never enqueue its Stop behind a still-pending Start.
        public async Task<bool> TryEndAfterStartupAsync(Func<bool> canEndNow)
        {
            Task<bool> ending;
            lock (_endGate)
            {
                if (_finalEnding is not null) ending = _finalEnding;
                else if (_earlyEnding is not null) ending = _earlyEnding;
                else
                {
                    if (!_startup.IsCompleted || !canEndNow()) return false;
                    ending = _earlyEnding = RunEndAsync(releaseOnFailure: false);
                }
            }

            return await ending.ConfigureAwait(false);
        }

        private async Task RunStartAsync(Func<CancellationToken, Task<bool>> preflight, Func<Task> start)
        {
            try
            {
                CancellationToken ct = _beforeDispatch.Token;
                if (!await preflight(ct).ConfigureAwait(false)) return;
                Task dispatched;
                lock (_endGate)
                {
                    ct.ThrowIfCancellationRequested();
                    // The Console may end during POST /start. Never cancel it from the shell:
                    // an HTTP cancellation is not proof Core didn't launch a process.
                    _startDispatched = true;
                    dispatched = start();
                }
                await dispatched.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_startDispatched && _beforeDispatch.IsCancellationRequested)
            {
            }
            catch (Exception ex) { _log("Console support apps start failed: " + ex.GetType().Name); }
        }

        private async Task<bool> RunEndAsync(bool releaseOnFailure)
        {
            bool stopConfirmed = false;
            try
            {
                try { await _beforeDispatch.CancelAsync().ConfigureAwait(false); }
                catch (AggregateException ex) { _log("Console support apps preflight cancellation failed: " + ex.GetType().Name); }

                await _startup.ConfigureAwait(false);
                // No start was sent: don't touch apps that could have been started outside this session.
                stopConfirmed = !_startDispatched || await _stop().ConfigureAwait(false);
                if (!stopConfirmed) _log("Console support apps stop not confirmed by Core.");
            }
            catch (Exception ex) { _log("Console support apps stop not confirmed: " + ex.GetType().Name); }
            finally
            {
                if (stopConfirmed || releaseOnFailure) Release();
            }
            return stopConfirmed;
        }

        private void Release()
        {
            _beforeDispatch.Dispose();
            _owner.Release(this);
        }
    }
}
