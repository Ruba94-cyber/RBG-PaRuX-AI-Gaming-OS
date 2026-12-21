namespace PaRuX.Server;

/// <summary>
/// Retry state for the Gaming Mode shutdown. A shutdown that leaves a local AI process running is retried until every
/// runtime has stopped, rather than being recorded as handled while VRAM is still held. The retry interval is fixed on
/// purpose: a resident that keeps VRAM is retried promptly and never waits out a growing back-off. The clock is passed
/// in, so the policy is tested without waiting.
/// </summary>
internal sealed class GamingShutdownRetry
{
    /// <summary>The wait after a failed attempt, and the wait before the first retry.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);

    private int _failures;
    private DateTime _nextAttemptUtc;

    /// <summary>True from the moment Gaming Mode starts until every runtime has stopped.</summary>
    public bool Pending { get; private set; }

    /// <summary>Why the most recent attempt did not finish, or null when none failed or the last one succeeded.</summary>
    public string? LastFailure { get; private set; }

    public int Failures => _failures;

    /// <summary>Outcome of the latest post-release GPU check on the Guard retry path: verified / unverified / not_released, or null before any check.</summary>
    public string? LastVerification { get; private set; }

    /// <summary>Signed whole-adapter change in used MiB according to the latest check; null when unknown.</summary>
    public long? LastVramUsedChangeMib { get; private set; }

    /// <summary>Records what the verifier proved about the latest release attempt.</summary>
    public void RecordVerification(string outcome, long? observedUsedChangeMib)
    {
        LastVerification = outcome;
        LastVramUsedChangeMib = observedUsedChangeMib;
    }

    /// <summary>Gaming Mode started: the first attempt is due now.</summary>
    public void Begin(DateTime nowUtc)
    {
        Pending = true;
        _failures = 0;
        LastFailure = null;
        LastVerification = null;
        LastVramUsedChangeMib = null;
        _nextAttemptUtc = nowUtc;
    }

    public bool IsDue(DateTime nowUtc) => Pending && nowUtc >= _nextAttemptUtc;

    /// <summary>Every runtime stopped.</summary>
    public void Succeeded()
    {
        Pending = false;
        _failures = 0;
        LastFailure = null;
    }

    /// <summary>An attempt left something running. The next attempt is due one <see cref="RetryInterval"/> later.</summary>
    public void Failed(string reason, DateTime nowUtc)
    {
        _failures++;
        LastFailure = reason;
        _nextAttemptUtc = nowUtc + RetryInterval;
    }

    /// <summary>Gaming Mode ended, so no further shutdown attempts are needed.</summary>
    public void Cleared()
    {
        Pending = false;
        _failures = 0;
        LastFailure = null;
        LastVerification = null;
        LastVramUsedChangeMib = null;
    }
}

/// <summary>In-process custody for the existing persisted Gaming marker. Native stop runs outside the
/// marker gate so a successor GameStart closes AI immediately; old GameStop cannot clear its marker.</summary>
internal sealed class GamingMarkerTransition
{
    internal enum ReleaseResult { Released, StopUnconfirmed, MarkerChanged, MarkerUnconfirmed }

    private readonly object _gate = new();
    private object _generation = new();
    internal readonly record struct MarkerStamp(long Bytes, DateTime CreatedUtc, DateTime ModifiedUtc);

    internal bool Enter(Action writeMarker, Func<bool> stop, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            _generation = new object();
            writeMarker();
        }
        // Keep the existing hard-off process cleanup after publishing the marker.
        return stop();
    }

    internal ReleaseResult TryLeave(string path, Func<bool> stop, CancellationToken ct) =>
        TryLeave(() => Observe(path), () => File.Delete(path), stop, ct);

    internal ReleaseResult TryLeave(Func<MarkerStamp?> observe, Action remove, Func<bool> stop, CancellationToken ct)
    {
        object generation;
        MarkerStamp? held;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            generation = _generation;
            try { held = observe(); }
            catch (Exception ex) when (IsObservationFailure(ex)) { return ReleaseResult.MarkerUnconfirmed; }
        }

        // The guard may sample the marker while cleanup runs. Do not remove
        // it, claim success, or reopen a workload until both stops confirm.
        if (!stop()) return ReleaseResult.StopUnconfirmed;
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(generation, _generation)) return ReleaseResult.MarkerChanged;
            try
            {
                if (observe() != held) return ReleaseResult.MarkerChanged;
                if (held is not null) remove();
                return observe() is null ? ReleaseResult.Released : ReleaseResult.MarkerUnconfirmed;
            }
            catch (Exception ex) when (IsObservationFailure(ex)) { return ReleaseResult.MarkerUnconfirmed; }
        }
    }

    private static MarkerStamp? Observe(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("The Gaming marker is not an ordinary file.");
        // This supplements the in-process generation. It is not a native
        // held-handle guarantee against an unrelated writer of the same path.
        var info = new FileInfo(path);
        return new MarkerStamp(info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc);
    }

    private static bool IsObservationFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
