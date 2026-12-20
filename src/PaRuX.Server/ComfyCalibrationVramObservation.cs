using System.Globalization;

namespace PaRuX.Server;

/// <summary>
/// Diagnostic whole-adapter memory delta, not attribution to the calibration
/// process or a measurement of its allocated memory. Every admitted snapshot
/// must consist of exactly one stable NVIDIA adapter.
/// </summary>
internal sealed class ComfyCalibrationVramObservation
{
    private const long BytesPerMiB = 1024L * 1024;
    internal const string QueryArguments = "--query-gpu=uuid,memory.used --format=csv,noheader,nounits";

    private Guid? _adapter;
    private bool _invalid;
    private bool _baselineInventoryVerified;
    private bool _finalInventoryVerified;
    private int _idleSamples;
    private bool _activeSample;
    private long _idleBase = long.MaxValue;
    private long _peak;

    internal bool ObserveInventory(string? completeSnapshot, bool final)
    {
        if (!TryMatch(completeSnapshot, out long bytes)) return false;
        if (final)
        {
            _finalInventoryVerified = true;
        }
        else
        {
            _baselineInventoryVerified = true;
            AddReading(bytes, workloadStarted: false);
        }
        return true;
    }

    // The periodic sampler uses --loop-ms, whose CSV lines have no snapshot
    // boundaries. A line cannot prove inventory cardinality on its own.
    // Reject any unknown/different line, and require complete inventory
    // confirmations from separate non-looping queries around the sample run.
    internal void AddSample(string? line, bool workloadStarted)
    {
        if (TryMatch(line, out long bytes)) AddReading(bytes, workloadStarted);
    }

    private bool TryMatch(string? line, out long bytes)
    {
        bytes = 0;
        if (_invalid) return false;
        if (!TryReadSingleAdapter(line, out Guid adapter, out bytes)
            || (_adapter is { } first && first != adapter))
        {
            _invalid = true;
            return false;
        }
        _adapter = adapter;
        return true;
    }

    private void AddReading(long bytes, bool workloadStarted)
    {
        if (workloadStarted)
        {
            _activeSample = true;
            _peak = Math.Max(_peak, bytes);
        }
        else
        {
            _idleSamples = Math.Min(2, _idleSamples + 1);
            _idleBase = Math.Min(_idleBase, bytes);
        }
    }

    internal long? PeakDeltaBytes =>
        !_invalid && _baselineInventoryVerified && _finalInventoryVerified && _idleSamples == 2 && _activeSample
            ? Math.Max(0, _peak - _idleBase) : null;

    internal static bool TryReadSingleAdapter(string? output, out Guid adapter, out long bytes)
    {
        adapter = default;
        bytes = 0;
        // The inventory caller passes the entire output. More than one row
        // is ambiguous even when both rows happen to have the same identity.
        if (string.IsNullOrWhiteSpace(output) || output.Length > 256) return false;
        ReadOnlySpan<char> line = output.AsSpan().Trim();
        if (line.Contains('\n') || line.Contains('\r')) return false;
        int comma = line.IndexOf(',');
        if (comma < 0) return false;
        ReadOnlySpan<char> id = line[..comma].Trim();
        if (!TryReadNvidiaUuid(id, out adapter)
            || !long.TryParse(line[(comma + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long mib)
            || mib > long.MaxValue / BytesPerMiB)
            return false;
        bytes = mib * BytesPerMiB;
        return true;
    }

    internal static bool TryReadNvidiaUuid(ReadOnlySpan<char> id, out Guid adapter)
    {
        adapter = default;
        return id.Length == 40 && id.StartsWith("GPU-", StringComparison.Ordinal)
            && Guid.TryParseExact(id[4..], "D", out adapter) && adapter != Guid.Empty;
    }

}
