using System.Diagnostics;

namespace PaRuX.Server;

/// <summary>
/// After a completed media job, share one ten-minute idle timer for ComfyUI's cached weights
/// and the dedicated text assistant. An exclusive lease drains admitted generation before release.
/// ComfyUI can stay warm without its cached weights; the assistant is not replaced until needed.
/// Gaming already hard-stops local AI. Partial and failed release attempts are reported separately.
/// </summary>
public sealed class MediaIdleReleaseService
{
    internal static readonly TimeSpan IdleExpiry = TimeSpan.FromMinutes(10);
    /// <summary>Owner prefix of the exclusive lease a generation holds; the release lease ("media-idle:release") does not match.</summary>
    internal const string JobOwnerPrefix = "media:";
    internal const string MusicJobOwner = "music-generate";

    public sealed record IdleReleaseStatus(string State, string Message, DateTime? AtUtc,
        bool? CachedModelsReleased = null, bool? AssistantUnloaded = null);

    internal sealed record Hooks(
        Func<bool> GamingActive,
        Func<CancellationToken, Task<bool>> Free,
        Func<CancellationToken, Task<bool?>> ReleaseAssistant,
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
            process.TryFreeOwnedIdleMediaCacheAsync,
            process.TryReleaseIdleMediaAssistantAsync,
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
        if (!owner.StartsWith(JobOwnerPrefix, StringComparison.Ordinal) && owner != MusicJobOwner) return;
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
            _status = new IdleReleaseStatus("armed", "Cached media models and the media assistant are released after " + (int)_hooks.IdleExpiry.TotalMinutes + " idle minutes.", _hooks.UtcNow());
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
        _timer = null; // RunAsync owns disposal.
    }

    private bool IsCurrent(CancellationTokenSource timer) { lock (_gate) return ReferenceEquals(_timer, timer); }

    private void Publish(CancellationTokenSource timer, string state, string message,
        bool? cachedModelsReleased = null, bool? assistantUnloaded = null)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_timer, timer)) return;
            _status = new IdleReleaseStatus(state, message, _hooks.UtcNow(), cachedModelsReleased, assistantUnloaded);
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

            bool freed = false;
            string? freeError = null;
            try { freed = await _hooks.Free(timer.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            { freeError = ex.GetType().Name; }

            timer.Token.ThrowIfCancellationRequested();
            if (!IsCurrent(timer)) return;
            if (_hooks.GamingActive())
            {
                Publish(timer, "skipped", "Gaming Mode started during cache release; the idle timer did not touch the media assistant.", freed);
                return;
            }

            // The cache endpoint and the dedicated assistant have separate ownership and failure modes.
            bool? assistantReleased;
            string? assistantError = null;
            try { assistantReleased = await _hooks.ReleaseAssistant(timer.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                assistantReleased = false;
                assistantError = ex.GetType().Name;
            }

            timer.Token.ThrowIfCancellationRequested();
            if (_hooks.GamingActive() && assistantReleased is null)
            {
                Publish(timer, "skipped", "Gaming Mode started during idle release; no assistant release was confirmed.", freed);
                return;
            }

            string media = freed ? "ComfyUI unloaded its cached models and stays warm."
                : freeError is not null ? "ComfyUI cache release failed: " + freeError + "."
                : "ComfyUI did not confirm cache release.";
            string assistant = assistantReleased switch
            {
                true => " The media assistant was unloaded.",
                false when assistantError is not null => " Media assistant release failed: " + assistantError + ".",
                false => " The media assistant could not be safely unloaded.",
                null => " No media assistant was resident."
            };
            string state = freed && assistantReleased != false ? "released"
                : freed || assistantReleased == true ? "partially-released"
                : freeError is not null || assistantError is not null ? "failed" : "not-released";
            Publish(timer, state, media + assistant, freed, assistantReleased);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Publish(timer, "failed", "Releasing idle media models failed: " + ex.GetType().Name);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_timer, timer)) _timer = null;
                timer.Dispose();
            }
        }
    }
}
