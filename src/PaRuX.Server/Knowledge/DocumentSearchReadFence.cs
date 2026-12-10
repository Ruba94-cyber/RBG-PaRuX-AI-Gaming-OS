namespace PaRuX.Server.Knowledge;

/// <summary>Cooperative cancellation around synchronous provider reads.
/// This does not interrupt an executing SQLite or model call.</summary>
internal static class DocumentSearchReadFence
{
    internal static bool ReadCurrent(Func<bool> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool available = read();
        ct.ThrowIfCancellationRequested();
        return available;
    }
}
