using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PaRuX.Server;

// Unregistered: the ordinary job service, routes and artifact store must never receive these
// requests. A future local endpoint must establish the trusted caller and isolate the renderer.
internal enum PrivateComicPanelJobPhase { Reserved, Rendering, Ready, Refused, Unavailable }

internal sealed record PrivateComicPanelModel(string VariantId, string PublisherSha256, string RuntimeSha256);
internal sealed record PrivateComicPanelRequest(Guid AttemptId, string ReviewedPrompt, PrivateComicPanelModel ExactLocalModel);
internal sealed record PrivateComicPanelJobHandle(Guid CoreEpoch, Guid AttemptId, Guid JobId);
internal sealed record PrivateComicPanelDispatch(PrivateComicPanelJobHandle Handle, PrivateComicPanelRequest Request);
internal sealed record PrivateComicPanelObservation(PrivateComicPanelJobPhase Phase, string? Sha256, long? PngLength);
internal sealed record PrivateComicPanelPayload(byte[] Png) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(Png);
}

/// <summary>A volatile, bounded queue boundary for one isolated Standard-lane comic render.
/// No renderer is started here. Observation can never reserve or dispatch an attempt.
/// An exact, authenticated desktop client lease must be supplied by a future caller.</summary>
internal sealed class PrivateComicPanelJobs
{
    internal const int MaximumPanelBytes = 25 * 1024 * 1024;
    private const long MaximumRetainedBytes = 64L * 1024 * 1024;
    private const int MaximumAttemptsPerCoreEpoch = 1_024;
    private const int MaximumRetainedPanels = 4;
    private static readonly TimeSpan ReservationLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RenderObservationLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly HashSet<Guid> _usedAttempts = [];
    private readonly Dictionary<Guid, Entry> _observable = [];
    private Entry? _active;
    private long _latestTimestamp;

    internal PrivateComicPanelJobs(TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _latestTimestamp = clock.GetTimestamp();
    }

    /// <summary>Reserves a fresh attempt only when this exact local model was reviewed and freshly admitted.
    /// An absent/changed admission cannot be replaced by a default or another route.</summary>
    internal PrivateComicPanelJobHandle? TryReserve(Guid desktopLease, PrivateComicPanelRequest? request,
        PrivateComicPanelModel? currentlyAdmittedStandard, bool gamingActive)
    {
        if (desktopLease == Guid.Empty || gamingActive || request is null || !ValidRequest(request)
            || request.ExactLocalModel != currentlyAdmittedStandard) return null;
        lock (_gate)
        {
            long now = ObserveClock();
            Sweep(now);
            if (_active is not null || _usedAttempts.Count >= MaximumAttemptsPerCoreEpoch
                || _usedAttempts.Contains(request.AttemptId)
                || _observable.Values.Count(entry => entry.Phase == PrivateComicPanelJobPhase.Ready) >= MaximumRetainedPanels)
                return null;
            var handle = new PrivateComicPanelJobHandle(_epoch, request.AttemptId, Guid.NewGuid());
            var entry = new Entry(desktopLease, handle, request, now);
            _usedAttempts.Add(request.AttemptId);
            _observable.Add(handle.JobId, entry);
            _active = entry;
            return handle;
        }
    }

    /// <summary>The isolated worker must freshly re-admit the exact installed model and supply the
    /// same desktop lease. This is the only transition granting a render operation.</summary>
    internal PrivateComicPanelDispatch? TryTakeForDispatch(Guid desktopLease, PrivateComicPanelJobHandle? handle,
        PrivateComicPanelModel? currentlyAdmittedStandard, bool gamingActive)
    {
        lock (_gate)
        {
            long now = ObserveClock();
            Sweep(now);
            if (!TryMatch(desktopLease, handle, out var entry) || entry != _active
                || entry.Phase != PrivateComicPanelJobPhase.Reserved || entry.Request is not { } request) return null;
            if (gamingActive || request.ExactLocalModel != currentlyAdmittedStandard)
            {
                RetireActive(entry, PrivateComicPanelJobPhase.Refused, now);
                return null;
            }
            entry.Phase = PrivateComicPanelJobPhase.Rendering;
            entry.Changed = now;
            return entry.Dispatch = new(entry.Handle, request);
        }
    }

    /// <summary>Accepts one bounded complete PNG from the exact dispatched attempt. The input is
    /// copied before validation; no caller-owned bytes, file paths or ordinary assets are retained.</summary>
    internal bool Finish(Guid desktopLease, PrivateComicPanelDispatch? dispatch, ReadOnlySpan<byte> png, bool gamingActive)
    {
        // A wrong caller, stale worker or oversized buffer cannot allocate a result.
        lock (_gate)
        {
            long now = ObserveClock();
            Sweep(now);
            if (!TryMatchWorker(desktopLease, dispatch, out var entry) || entry.Completing) return false;
            if (entry.Phase != PrivateComicPanelJobPhase.Rendering || gamingActive
                || png.Length is <= 0 or > MaximumPanelBytes)
            {
                RetireActive(entry, PrivateComicPanelJobPhase.Refused, now);
                return false;
            }
            entry.Completing = true;
        }
        byte[]? owned = null;
        try
        {
            owned = png.ToArray();
            bool valid = ValidPng(owned);
            string? digest = valid ? Convert.ToHexString(SHA256.HashData(owned)).ToLowerInvariant() : null;
            lock (_gate)
            {
                long now = ObserveClock();
                Sweep(now);
                if (!TryMatchWorker(desktopLease, dispatch, out var entry)) return false;
                long retained = _observable.Values.Sum(item => item.Png?.LongLength ?? 0);
                if (!valid || entry.Phase != PrivateComicPanelJobPhase.Rendering
                    || owned.LongLength > MaximumRetainedBytes - retained)
                {
                    RetireActive(entry, PrivateComicPanelJobPhase.Refused, now);
                    return false;
                }
                entry.Png = owned;
                entry.Sha256 = digest;
                owned = null;
                RetireActive(entry, PrivateComicPanelJobPhase.Ready, now);
                return true;
            }
        }
        finally { if (owned is not null) CryptographicOperations.ZeroMemory(owned); }
    }

    // Only a still-reserved request may be abandoned immediately. A dispatched worker
    // keeps the slot until it returns or independently acknowledges exit.
    internal bool AbandonReservation(Guid desktopLease, PrivateComicPanelJobHandle? handle)
    {
        lock (_gate)
        {
            long now = ObserveClock();
            Sweep(now);
            if (!TryMatch(desktopLease, handle, out var entry) || !ReferenceEquals(entry, _active)
                || entry.Phase != PrivateComicPanelJobPhase.Reserved) return false;
            RetireActive(entry, PrivateComicPanelJobPhase.Refused, now);
            return true;
        }
    }

    // Call only after the isolated worker acknowledges termination; timing out an observation
    // alone is not evidence that it is safe to dispatch another render.
    internal bool AcknowledgeWorkerExit(Guid desktopLease, PrivateComicPanelDispatch? dispatch)
    {
        lock (_gate)
        {
            long now = ObserveClock();
            Sweep(now);
            if (!TryMatchWorker(desktopLease, dispatch, out var entry)) return false;
            RetireActive(entry, PrivateComicPanelJobPhase.Refused, now);
            return true;
        }
    }

    internal PrivateComicPanelObservation Observe(Guid desktopLease, PrivateComicPanelJobHandle? handle)
    {
        lock (_gate)
        {
            Sweep(ObserveClock());
            return TryMatch(desktopLease, handle, out var entry)
                ? new(entry.Phase, entry.Sha256, entry.Png?.LongLength)
                : new(PrivateComicPanelJobPhase.Unavailable, null, null);
        }
    }

    // Reading private bytes is separate from status polling and requires the exact observed receipt.
    internal PrivateComicPanelPayload? ReadReady(Guid desktopLease, PrivateComicPanelJobHandle? handle, string sha256)
    {
        lock (_gate)
        {
            Sweep(ObserveClock());
            return TryMatch(desktopLease, handle, out var entry) && entry.Phase == PrivateComicPanelJobPhase.Ready
                && entry.Sha256 == sha256 && entry.Png is { } retained && Digest(sha256)
                ? new(retained.ToArray()) : null;
        }
    }

    private long ObserveClock() => _latestTimestamp = Math.Max(_latestTimestamp, _clock.GetTimestamp());

    private void Sweep(long now)
    {
        foreach (var entry in _observable.Values.ToArray())
        {
            var age = _clock.GetElapsedTime(entry.Changed, now);
            if (entry.Phase == PrivateComicPanelJobPhase.Reserved && age >= ReservationLifetime)
                RetireActive(entry, PrivateComicPanelJobPhase.Refused, now);
            else if (entry.Phase == PrivateComicPanelJobPhase.Rendering && age >= RenderObservationLifetime)
                entry.Phase = PrivateComicPanelJobPhase.Unavailable;
            else if (entry != _active && age >= ResultLifetime)
            {
                if (entry.Png is { } bytes) CryptographicOperations.ZeroMemory(bytes);
                _observable.Remove(entry.Handle.JobId);
            }
        }
    }

    private bool TryMatch(Guid desktopLease, PrivateComicPanelJobHandle? handle, out Entry entry)
    {
        entry = null!;
        if (desktopLease == Guid.Empty || handle is null || handle.CoreEpoch != _epoch
            || !_observable.TryGetValue(handle.JobId, out var exact) || exact.Lease != desktopLease || exact.Handle != handle)
            return false;
        entry = exact;
        return true;
    }

    private bool TryMatchWorker(Guid desktopLease, PrivateComicPanelDispatch? dispatch, out Entry entry) =>
        TryMatch(desktopLease, dispatch?.Handle, out entry) && ReferenceEquals(entry, _active)
        && ReferenceEquals(entry.Dispatch, dispatch);

    private void RetireActive(Entry entry, PrivateComicPanelJobPhase phase, long now)
    {
        entry.Phase = phase;
        entry.Changed = now;
        entry.Request = null;
        entry.Dispatch = null;
        if (ReferenceEquals(_active, entry)) _active = null;
    }

    private static bool ValidRequest(PrivateComicPanelRequest request) =>
        request.AttemptId != Guid.Empty && request.ExactLocalModel is { } model
        && model.VariantId is { Length: > 0 and <= 96 }
        && model.VariantId[0] is (>= 'a' and <= 'z' or >= '0' and <= '9')
        && model.VariantId.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.')
        && !model.VariantId.Contains("..", StringComparison.Ordinal)
        && Digest(model.PublisherSha256) && Digest(model.RuntimeSha256)
        && request.ReviewedPrompt is { Length: > 0 and <= 4_000 } prompt
        && PaRuX.Contracts.ComicStoryDraft.ValidLine(prompt, 4_000);

    private static bool Digest(string? text) => text is { Length: 64 }
        && text.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9') && text.Any(c => c != '0');

    private static bool ValidPng(ReadOnlySpan<byte> bytes)
    {
        if (!LocalPngEnvelope.IsComplete(bytes, MaximumPanelBytes)) return false;
        uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        return width <= 8192 && height <= 8192 && (ulong)width * height <= 16_777_216;
    }

    private sealed class Entry(Guid lease, PrivateComicPanelJobHandle handle, PrivateComicPanelRequest request, long changed)
    {
        internal Guid Lease { get; } = lease;
        internal PrivateComicPanelJobHandle Handle { get; } = handle;
        internal PrivateComicPanelRequest? Request { get; set; } = request;
        internal PrivateComicPanelDispatch? Dispatch { get; set; }
        internal bool Completing { get; set; }
        internal long Changed { get; set; } = changed;
        internal PrivateComicPanelJobPhase Phase { get; set; } = PrivateComicPanelJobPhase.Reserved;
        internal byte[]? Png { get; set; }
        internal string? Sha256 { get; set; }
    }
}
