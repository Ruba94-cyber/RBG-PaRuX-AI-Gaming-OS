using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>Small in-memory ledger; callers grant status only from the already-owned process monitor.</summary>
internal sealed class ManualGamePadSessionLedger
{
    private const int MaximumReceipts = 16;
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly object _gate = new();
    private readonly SortedDictionary<long, ManualGamePadSessionStatus> _receipts = new();
    private long _latestVersion;

    internal ManualGamePadSessionReceipt? TryRegister(long version, string gameId, string titleKey)
    {
        if (gameId.Length != 32 || !Guid.TryParseExact(gameId, "N", out var id) || id == Guid.Empty ||
            string.IsNullOrWhiteSpace(titleKey) || titleKey.Length > 256 || titleKey.Any(char.IsControl)) return null;
        lock (_gate)
        {
            if (version <= _latestVersion) return null;
            var identity = new ManualGamePadSessionIdentity(_epoch, version, gameId);
            _latestVersion = version;
            _receipts.Add(version, new(identity, ManualGamePadSessionStates.Active));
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
