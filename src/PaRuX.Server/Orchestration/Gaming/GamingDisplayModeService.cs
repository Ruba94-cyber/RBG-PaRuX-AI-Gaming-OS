using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Explicit, reversible resolution / refresh-rate changes.
/// Safety model: only monitors in the current topology and modes the driver lists are accepted; the mode is
/// driver-tested first; the change is session-temporary and reverts by itself unless confirmed within the
/// timeout; a persisted restore record lets a crash or restart revert it; one change at a time; never while
/// Gaming owns the machine. HDR, VRR and colour settings are not touched.
/// </summary>
public sealed class GamingDisplayModeService : IDisposable
{
    internal static readonly TimeSpan DefaultConfirmTimeout = TimeSpan.FromSeconds(15);

    internal sealed record PendingRecord(string DisplayId, DisplayModeEntry Previous, DateTime DeadlineUtc,
        string? StableDisplayId = null);

    private readonly IDisplayModeApi _api;
    private readonly GamingDisplayTopologyService _topology;
    private readonly Func<bool> _gamingActive;
    private readonly string _recordPath;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private PendingRecord? _pending;
    private DisplayModeEntry? _applied;
    private long? _confirmationStartedAt;
    private ITimer? _timer;
    private readonly TimeProvider _clock;
    private long _generation; // identifies the pending change a timer callback belongs to
    private string _lastMessage = "No display change is pending.";

    public GamingDisplayModeService(GamingDisplayTopologyService topology, LocalRuntimeService runtime)
        : this(new WindowsDisplayModeApi(), topology, () => runtime.GamingMode,
            Path.Combine(Path.GetDirectoryName(LocalAiPaths.GameMarkerFile)!, "display-revert.json"), DefaultConfirmTimeout) { }

    internal GamingDisplayModeService(IDisplayModeApi api, GamingDisplayTopologyService topology, Func<bool> gamingActive,
        string recordPath, TimeSpan timeout, TimeProvider? clock = null)
    {
        _api = api;
        _topology = topology;
        _gamingActive = gamingActive;
        _recordPath = recordPath;
        _timeout = timeout;
        _clock = clock ?? TimeProvider.System;
    }

    public GamingDisplayChangeStatusDto Status()
    {
        lock (_gate)
        {
            if (_pending is null) return new(false, null, 0, _lastMessage);
            int seconds = (int)Math.Max(0, Math.Ceiling(ConfirmationRemaining().TotalSeconds));
            return new(true, _pending.DisplayId, seconds, _lastMessage);
        }
    }

    private TimeSpan ConfirmationRemaining() => _confirmationStartedAt is long start
        ? _timeout - _clock.GetElapsedTime(start)
        : TimeSpan.Zero; // A record from an earlier process is restore-only.

    /// <summary>Distinct modes the driver lists for a known monitor (largest first, bounded).</summary>
    public IReadOnlyList<GamingDisplayModeOptionDto> Modes(string displayId)
    {
        string id = displayId ?? string.Empty;
        if (!_topology.Snapshot().Displays.Any(d => string.Equals(d.DisplayId, id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("That monitor is not part of the current display topology.");
        return _api.Supported(id)
            .Where(m => m.Width > 0 && m.Height > 0 && m.RefreshRateHz >= 24)
            .Select(m => new GamingDisplayModeOptionDto(m.Width, m.Height, m.RefreshRateHz))
            .Distinct()
            .OrderByDescending(m => (long)m.Width * m.Height).ThenByDescending(m => m.RefreshRateHz)
            .Take(200)
            .ToArray();
    }

    public GamingDisplayChangeStatusDto Request(GamingDisplayModeChangeRequest request)
    {
        if (!OperatingSystem.IsWindows() && _api is WindowsDisplayModeApi)
            throw new InvalidOperationException("Display changes require a Windows desktop.");
        lock (_gate)
        {
            if (_gamingActive())
                throw new InvalidOperationException("Leave Gaming before changing the display mode.");
            if (_pending is not null)
                throw new InvalidOperationException("Confirm or revert the pending display change first.");

            string id = request.DisplayId ?? string.Empty;
            GamingDisplaySnapshotDto topology = _topology.SnapshotForMutation();
            GamingDisplayModeDto[] matchingDisplays = topology is { Supported: true }
                ? topology.Displays.Where(d =>
                    string.Equals(d.DisplayId, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray()
                : Array.Empty<GamingDisplayModeDto>();
            if (matchingDisplays.Length != 1)
                throw new ArgumentException("That monitor is not uniquely part of the current display topology.");
            string? stable = matchingDisplays[0].StableId;
            if (!PlayniteTvConnectionGate.IsStrongDisplayId(stable)) stable = null;
            if (stable is not null && !HasCompleteTarget(topology, id, stable))
                throw new ArgumentException("That monitor identity is ambiguous in the current display topology.");
            // A resolution/Hz switch is NOT an atomic HDR/WCG restore operation.
            // Reject advanced-color mode changes at the Core boundary until a
            // separately tested, crash-safe full display-state transaction exists.
            if (GameDisplayModeTargetPolicy.NeedsColorSafeTransaction(matchingDisplays[0]))
                throw new InvalidOperationException(
                    "HDR or Wide Color is active on this monitor. A resolution/refresh change may disable it; use Windows display settings until PaRuX supports crash-safe color restoration.");

            DisplayModeEntry current = _api.Current(id)
                ?? throw new InvalidOperationException("Windows did not report the current mode of that monitor.");
            DisplayModeEntry target = _api.Supported(id)
                .Where(m => m.Width == request.Width && m.Height == request.Height && m.RefreshRateHz == request.RefreshRateHz)
                .OrderByDescending(m => m.BitsPerPixel == current.BitsPerPixel)
                .ThenByDescending(m => m.BitsPerPixel)
                .Select(m => m with { X = current.X, Y = current.Y })
                .FirstOrDefault()
                ?? throw new ArgumentException("That monitor does not list this resolution and refresh rate.");

            if (target.Width == current.Width && target.Height == current.Height && target.RefreshRateHz == current.RefreshRateHz)
            {
                _lastMessage = "The monitor already uses that mode.";
                return new(false, null, 0, _lastMessage);
            }
            if (!_api.Test(id, target))
                throw new InvalidOperationException("The display driver rejected that mode.");
            // Re-check right before the change: the TV can reconnect or
            // enable HDR between the driver test and the session mode write.
            if (_gamingActive())
                throw new InvalidOperationException("Leave Gaming before changing the display mode.");
            GamingDisplaySnapshotDto latest = _topology.SnapshotForMutation();
            GamingDisplayModeDto[] currentDisplay = latest is { Supported: true }
                ? latest.Displays.Where(d =>
                    string.Equals(d.DisplayId, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray()
                : Array.Empty<GamingDisplayModeDto>();
            if (currentDisplay.Length != 1 || !HasCompleteTarget(latest, id, stable) ||
                GameDisplayModeTargetPolicy.NeedsColorSafeTransaction(currentDisplay[0]))
                throw new InvalidOperationException(
                    "The display or its HDR/WCG state changed during validation; nothing was applied.");

            // Topology can still name the same monitor after another app or
            // Windows Display Settings selects a different mode or position.
            // Do not journal an obsolete mode as the owner's restore point.
            if (!HasExactCurrentMode(id, current) ||
                (stable is not null && !HasCompleteTarget(_topology.SnapshotForMutation(), id, stable)))
                throw new InvalidOperationException(
                    "The live display mode or monitor identity changed or could not be verified during validation; nothing was applied.");
            if (_gamingActive())
                throw new InvalidOperationException("Leave Gaming before changing the display mode.");

            var record = new PendingRecord(id, current, _clock.GetUtcNow().UtcDateTime + _timeout, stable);
            SaveRecord(record);
            if (!_api.ApplyTemporary(id, target))
            {
                DeleteRecord();
                throw new InvalidOperationException("Windows could not apply that mode; nothing was changed.");
            }
            _pending = record;
            _applied = target;
            _confirmationStartedAt = _clock.GetTimestamp();
            _timer?.Dispose();
            long generation = ++_generation;
            _timer = _clock.CreateTimer(_ => { try { TimedRevert(generation); } catch { } },
                null, _timeout, Timeout.InfiniteTimeSpan);
            _lastMessage = "Display changed temporarily. Confirm to keep it; otherwise it reverts automatically.";
            return Status();
        }
    }

    /// <summary>Keeps the new mode: the session-temporary change becomes the monitor's saved default.</summary>
    public GamingDisplayChangeStatusDto Confirm()
    {
        lock (_gate)
        {
            if (_pending is null) throw new InvalidOperationException("There is no pending display change.");
            // A restore-only record loaded after a crash cannot be "confirmed".
            if (_applied is null)
                throw new InvalidOperationException("A previous display mode must be restored before applying a new one.");
            string id = _pending.DisplayId;
            if (!HasExactCurrentMode(id, _applied) || !HasCompleteTarget(_pending))
            {
                _lastMessage = "The pending display mode changed or could not be verified. It was not saved; the restore point was kept.";
                return Status();
            }
            // The timeout callback may already be queued but waiting for
            // this gate. Never persist a mode after its confirmation window.
            if (ConfirmationRemaining() <= TimeSpan.Zero)
                return Revert("The change was not confirmed in time and was reverted.");
            if (!_api.ApplyPermanent(id, _applied))
            {
                // Keep both the restore journal and automatic timeout.
                _lastMessage = "Windows could not save that mode. It is still unconfirmed; revert or retry before the timeout.";
                return Status();
            }
            if (!HasExactCurrentMode(id, _applied) || !HasCompleteTarget(_pending))
            {
                _lastMessage = "Windows accepted the save, but PaRuX could not verify the active display mode. The restore point was kept.";
                return Status();
            }
            _timer?.Dispose();
            _timer = null;
            _pending = null;
            _applied = null;
            _confirmationStartedAt = null;
            _generation++;
            DeleteRecord();
            _lastMessage = "Display change confirmed and saved.";
            return new(false, null, 0, _lastMessage);
        }
    }

    public GamingDisplayChangeStatusDto Revert() => Revert("Display change reverted.");

    // A timer callback that was already queued when its change was confirmed/reverted must never
    // revert a newer change: it only acts if it still belongs to the current pending generation.
    private void TimedRevert(long generation)
    {
        lock (_gate)
        {
            if (generation != _generation || _pending is null) return;
            Revert("The change was not confirmed in time and was reverted.");
        }
    }

    private GamingDisplayChangeStatusDto Revert(string message)
    {
        lock (_gate)
        {
            if (_pending is null) return new(false, null, 0, _lastMessage);
            _timer?.Dispose();
            _timer = null;
            if (UnboundMonitorGone(_pending))
            {
                // The old record has no identity to await or rebind. A
                // positively absent alias can retire this legacy receipt.
                _pending = null;
                _applied = null;
                _confirmationStartedAt = null;
                _generation++;
                DeleteRecord();
                _lastMessage = "The monitor is no longer connected; there was nothing to restore.";
                return new(false, null, 0, _lastMessage);
            }
            if (!CanRestore(_pending) || !ApplyAndVerifyPrevious(_pending))
            {
                // Keep the record: the next Revert call or the next start retries.
                _lastMessage = "PaRuX could not verify the previous display mode. Try Revert again.";
                return new(true, _pending.DisplayId, 0, _lastMessage);
            }
            _pending = null;
            _applied = null;
            _confirmationStartedAt = null;
            _generation++;
            DeleteRecord();
            _lastMessage = message;
            return new(false, null, 0, _lastMessage);
        }
    }

    /// <summary>Called at startup: a record left by a crash during an unconfirmed change is reverted.</summary>
    public bool RecoverPendingAfterRestart()
    {
        lock (_gate)
        {
            if (_pending is not null) return false;
            PendingRecord? record = LoadRecord();
            if (record is null) return false;

            // An absent legacy alias has no recorded identity to await.
            if (UnboundMonitorGone(record))
            {
                DeleteRecord();
                _lastMessage = "A display change left unconfirmed by a previous run targeted a monitor that is no longer connected.";
                return false;
            }

            // A journal on disk is not authority to control an unknown display.
            // Keep it for diagnosis, but never apply a stale/invalid device mode.
            if (!CanRestore(record))
            {
                _pending = record;
                _lastMessage = "The saved display restore point does not match an available monitor/mode. The record was kept for recovery.";
                return false;
            }

            if (ApplyAndVerifyPrevious(record))
            {
                DeleteRecord();
                _lastMessage = "A display change left unconfirmed by a previous run was reverted.";
                return true;
            }

            // Preserve in-memory pending state so the manual Revert action
            // retries the saved mode rather than silently reporting a no-op.
            _pending = record;
            _lastMessage = "Automatic display recovery could not verify the previous mode; use Revert once the monitor is available.";
            return false;
        }
    }

    /// <summary>Retire only a legacy/name-only receipt whose alias is positively absent.</summary>
    private bool UnboundMonitorGone(PendingRecord record)
    {
        if (record.StableDisplayId is not null) return false; // a bound monitor can reconnect
        try
        {
            var snapshot = _topology.SnapshotForMutation();
            return snapshot.Supported && snapshot.Displays.Count > 0 &&
                !snapshot.Displays.Any(d => string.Equals(d.DisplayId, record.DisplayId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private bool HasCompleteTarget(PendingRecord record)
    {
        try
        {
            return HasCompleteTarget(_topology.SnapshotForMutation(), record.DisplayId, record.StableDisplayId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool HasCompleteTarget(GamingDisplaySnapshotDto snapshot, string displayId, string? stableDisplayId)
    {
        if (!snapshot.Supported) return false;
        if (stableDisplayId is not null)
            return PlayniteTvConnectionGate.Matches(snapshot, new(displayId, stableDisplayId));
        return snapshot.Displays.Any(d => string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase));
    }

    private bool HasExactCurrentMode(string displayId, DisplayModeEntry expected)
    {
        try
        {
            return _api.Current(displayId) == expected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private bool ApplyAndVerifyPrevious(PendingRecord record)
    {
        try
        {
            // A driver acknowledgement is not proof of the active mode. Keep
            // the journal unless a new read confirms the entire saved mode.
            // The previous mode list is a separate driver call. Recheck
            // topology after it so an incomplete result cannot authorize a write.
            return HasCompleteTarget(record) &&
                _api.ApplyTemporary(record.DisplayId, record.Previous) &&
                HasExactCurrentMode(record.DisplayId, record.Previous) &&
                HasCompleteTarget(record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private bool CanRestore(PendingRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.DisplayId) ||
            record.Previous is null ||
            record.Previous.Width <= 0 || record.Previous.Height <= 0 ||
            record.Previous.RefreshRateHz < 24)
            return false;
        try
        {
            if (!HasCompleteTarget(record))
                return false;
            return _api.Supported(record.DisplayId).Any(m =>
                m.Width == record.Previous.Width && m.Height == record.Previous.Height &&
                m.RefreshRateHz == record.Previous.RefreshRateHz &&
                m.BitsPerPixel == record.Previous.BitsPerPixel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A temporarily disconnected monitor or failing display driver is
            // not a reason to discard the only restore journal.
            return false;
        }
    }

    private void SaveRecord(PendingRecord record)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_recordPath)!);
            string temp = _recordPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record));
            File.Move(temp, _recordPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a restore record the change must not be made.
            throw new InvalidOperationException("The display restore point could not be saved; nothing was changed.");
        }
    }

    private PendingRecord? LoadRecord()
    {
        try
        {
            if (!File.Exists(_recordPath) || new FileInfo(_recordPath).Length > 4096) return null;
            return JsonSerializer.Deserialize<PendingRecord>(File.ReadAllText(_recordPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void DeleteRecord()
    {
        try { File.Delete(_recordPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            // Host shutdown with an unconfirmed change: restore now (best effort). If this fails the
            // journal stays on disk and RecoverPendingAfterRestart retries at the next start.
            if (_pending is not null && _applied is not null)
            {
                try { Revert("The service stopped before the display change was confirmed; it was reverted."); }
                catch { }
            }
        }
    }
}
