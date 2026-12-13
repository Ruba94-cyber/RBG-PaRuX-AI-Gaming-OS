using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>Small in-memory ledger; callers grant status only from the already-owned process monitor.</summary>
internal sealed class ManualGamePadSessionLedger
{
    private const int MaximumReceipts = 16;
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly object _gate = new();
    private readonly SortedDictionary<long, ManualGamePadSessionStatus> _receipts = new();
    private long _latestWorkloadVersion;
    private long _latestReceiptVersion;
    private bool _latestWasPlaynite;

    internal ManualGamePadSessionReceipt? TryRegister(long workloadVersion, string gameId, string titleKey) =>
        TryRegisterCore(workloadVersion, gameId, titleKey, playnite: false);

    // Playnite may keep the same Gaming workload while switching to another verified process.
    // Only the exact ended Playnite receipt, not a missing or unknown observation, permits replacement.
    internal ManualGamePadSessionReceipt? TryRegisterPlaynite(long workloadVersion, string gameId, string titleKey) =>
        TryRegisterCore(workloadVersion, gameId, titleKey, playnite: true);

    private ManualGamePadSessionReceipt? TryRegisterCore(long workloadVersion, string gameId, string titleKey, bool playnite)
    {
        if (workloadVersion <= 0 ||
            gameId.Length != 32 || !Guid.TryParseExact(gameId, "N", out var id) || id == Guid.Empty ||
            string.IsNullOrWhiteSpace(titleKey) || titleKey.Length > 256 || titleKey.Any(char.IsControl)) return null;
        lock (_gate)
        {
            if (workloadVersion < _latestWorkloadVersion || _latestReceiptVersion == long.MaxValue) return null;
            if (workloadVersion == _latestWorkloadVersion &&
                (!playnite || !_latestWasPlaynite ||
                 !_receipts.TryGetValue(_latestReceiptVersion, out var previous) ||
                 previous.State != ManualGamePadSessionStates.Ended)) return null;

            // Desktop orders pad observations by this value, not by the workload generation.
            // Keep the historical wire value when possible and never reuse it after a replacement.
            long receiptVersion = Math.Max(workloadVersion, _latestReceiptVersion + 1);
            var identity = new ManualGamePadSessionIdentity(_epoch, receiptVersion, gameId);
            _receipts.Add(receiptVersion, new(identity, ManualGamePadSessionStates.Active));
            _latestWorkloadVersion = workloadVersion;
            _latestReceiptVersion = receiptVersion;
            _latestWasPlaynite = playnite;
            if (_receipts.Count > MaximumReceipts) _receipts.Remove(_receipts.Keys.First());
            return new(identity, titleKey);
        }
    }

    internal ManualGamePadSessionStatus? Get(ManualGamePadSessionIdentity identity)
    {
        lock (_gate)
            return _receipts.TryGetValue(identity.Version, out var current) && current.Identity == identity ? current : null;
    }

    internal void Finish(ManualGamePadSessionIdentity identity, bool exactExitConfirmed)
    {
        lock (_gate)
        {
            if (!_receipts.TryGetValue(identity.Version, out var current) || current.Identity != identity ||
                current.State != ManualGamePadSessionStates.Active) return;
            _receipts[identity.Version] = current with
            {
                State = exactExitConfirmed ? ManualGamePadSessionStates.Ended : ManualGamePadSessionStates.Unknown
            };
        }
    }
}
