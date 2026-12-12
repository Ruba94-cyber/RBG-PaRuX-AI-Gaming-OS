namespace PaRuX.Server;

/// <summary>
/// One local dispatch per validated comic request ID while work is active or recent.
/// This process-local fence stores IDs only; it is not lane consent or runtime proof.
/// </summary>
internal sealed class ComicOperationAdmission(TimeProvider time)
{
    internal const int MaximumTracked = 256;
    internal static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(5);
    private readonly Dictionary<Guid, Entry> _operations = [];
    private readonly object _gate = new();

    internal IDisposable? TryBegin(Guid id)
    {
        if (id == Guid.Empty) return null;
        lock (_gate)
        {
            long now = time.GetTimestamp();
            // The ledger is small and hard-capped. When full, never evict a live
            // operation or an unexpired claim just to accept another request.
            foreach (var (key, entry) in _operations)
                if (entry.CompletedAt is long completion && time.GetElapsedTime(completion, now) >= ReplayWindow)
                    _operations.Remove(key);
            if (_operations.Count >= MaximumTracked || _operations.ContainsKey(id)) return null;
            var admitted = new Entry(this, id);
            _operations.Add(id, admitted);
            return admitted;
        }
    }

    private sealed class Entry(ComicOperationAdmission owner, Guid id) : IDisposable
    {
        internal long? CompletedAt { get; private set; }

        public void Dispose()
        {
            lock (owner._gate)
                if (owner._operations.TryGetValue(id, out Entry? current) && ReferenceEquals(current, this))
                    CompletedAt ??= owner.GetTimestamp();
        }
    }

    private long GetTimestamp() => time.GetTimestamp();
}
