using System;

namespace PaRuX.Services;

/// <summary>
/// Holds the coding loop's "context too small" note until the run's final outcome is known. The condition is often
/// transient: the loop first tries bounded evidence compaction and an automatic context increase, and a run that recovers
/// must not show the warning. Only a run that ends without recovering emits it, once.
/// </summary>
public sealed class CodingContextTooSmallNotice
{
    private string? _pending;
    private bool _emitted;

    /// <summary>Remembers the first observed note. Later observations do not replace it, and nothing is kept after it was emitted.</summary>
    public void Record(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (_pending is null && !_emitted) _pending = message;
    }

    /// <summary>Returns the pending note once, for a run that ended without recovering; null when nothing is pending.</summary>
    public string? TakeFinal()
    {
        if (_pending is null) return null;
        string message = _pending;
        _pending = null;
        _emitted = true;
        return message;
    }
}
