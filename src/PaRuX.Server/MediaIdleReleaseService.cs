using System.Diagnostics;

namespace PaRuX.Server;

/// <summary>
/// Releases ComfyUI's cached weights when media has been idle. After a job (any outcome) a 10-minute timer is armed; every new job
/// cancels and re-arms it. When it fires it takes the same exclusive lease the prewarm expiry uses, which proves no media job and no
/// text generation is mid-flight, then asks ComfyUI to /free its models (the process stays warm at about 1 GiB). One attempt per idle
/// period: a failed or no-op free is reported and not retried. Gaming Mode skips it (Gaming already hard-stops local AI).
/// </summary>
public sealed class MediaIdleReleaseService
{
    internal static readonly TimeSpan IdleExpiry = TimeSpan.FromMinutes(10);
    /// <summary>Owner prefix of the exclusive lease a generation holds; the release lease ("media-idle:release") does not match.</summary>
    internal const string JobOwnerPrefix = "media:";

    public sealed record IdleReleaseStatus(string State, string Message, DateTime? AtUtc);

    internal sealed record Hooks(
        Func<bool> GamingActive,
        Func<CancellationToken, Task<bool>> Free,
        Func<CancellationToken, ValueTask<MediaExecutionCoordinator.Lease>> AcquireLease,
        Func<TimeSpan, CancellationToken, Task> Delay,
        Func<DateTime> UtcNow,
        TimeSpan IdleExpiry);

    private readonly Hooks _hooks;
    private readonly object _gate = new();
    private IdleReleaseStatus _status = new("idle", "No media job has finished yet.", null);
    private CancellationTokenSource? _timer;
    private Task _running = Task.CompletedTask;

    public MediaIdleReleaseService(LocalRuntimeService runtime, LocalAiProcessManager process)
        : this(new Hooks(
            () => runtime.GamingMode,
            process.TryFreeMediaCachedModelsAsync,
            ct => MediaExecutionCoordinator.Current.AcquireAsync("media-idle:release", ct),
            (delay, ct) => Task.Delay(delay, ct),
            () => DateTime.UtcNow,
            IdleExpiry))
    {
        MediaExecutionCoordinator.Current.MediaLeaseChanged += OnLeaseChanged;
    }

    internal MediaIdleReleaseService(Hooks hooks) => _hooks = hooks;

    public IdleReleaseStatus Snapshot()
    {
        lock (_gate) return _status;
    }

    /// <summary>Test seam: completes when the timer task armed most recently has finished.</summary>
    internal Task WhenIdleForTests() { lock (_gate) return _running; }

    internal void OnLeaseChanged(string owner, bool acquired)
    {
        if (!owner.StartsWith(JobOwnerPrefix, StringComparison.Ordinal)) return;
        if (acquired) JobStarted(); else JobFinished();
    }

    /// <summary>A job took the GPU: whatever was counting down no longer applies.</summary>
    internal void JobStarted()
    {
        lock (_gate)
        {
            CancelTimerUnderLock();
            _status = new IdleReleaseStatus("busy", "A media job is running.", _hooks.UtcNow());
        }
    }

    /// <summary>A job ended (success, failure or cancel): start a fresh idle countdown.</summary>
    internal void JobFinished()
    {
        lock (_gate)
        {
            CancelTimerUnderLock();
            var timer = new CancellationTokenSource();
            _timer = timer;
            _status = new IdleReleaseStatus("armed", "Cached media models are released after " + (int)_hooks.IdleExpiry.TotalMinutes + " idle minutes.", _hooks.UtcNow());
            _running = Task.Run(() => RunAsync(timer));
        }
    }

    public void CancelPending()
    {
        lock (_gate) CancelTimerUnderLock();
    }

    private void CancelTimerUnderLock()
    {
        _timer?.Cancel();
        _timer = null; // the cancelled source is left to the GC: its running task may still read the token
    }

    private bool IsCurrent(CancellationTokenSource timer) { lock (_gate) return ReferenceEquals(_timer, timer); }

    private void Publish(CancellationTokenSource timer, string state, string message)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_timer, timer)) return;
            _status = new IdleReleaseStatus(state, message, _hooks.UtcNow());
        }
        Trace.TraceInformation("Media idle release: " + state + " - " + message);
    }

    private async Task RunAsync(CancellationTokenSource timer)
    {
        try
        {
            await _hooks.Delay(_hooks.IdleExpiry, timer.Token).ConfigureAwait(false);
            if (_hooks.GamingActive())
            {
                Publish(timer, "skipped", "Gaming Mode is active; local AI is already stopped.");
                return;
            }

            // Taking the exclusive lease proves no media job and no text generation is mid-flight while the weights are unloaded.
            await using MediaExecutionCoordinator.Lease lease = await _hooks.AcquireLease(timer.Token).ConfigureAwait(false);
            if (!IsCurrent(timer)) return;
            if (_hooks.GamingActive())
            {
                Publish(timer, "skipped", "Gaming Mode is active; local AI is already stopped.");
                return;
            }

            bool freed = await _hooks.Free(timer.Token).ConfigureAwait(false);
            if (freed) Publish(timer, "released", "Idle media models were unloaded from memory; ComfyUI stays warm.");
            else Publish(timer, "not-released", "ComfyUI was not running or did not accept the request; nothing was reported released.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Publish(timer, "failed", "Releasing idle media models failed: " + ex.Message);
        }
    }
}
