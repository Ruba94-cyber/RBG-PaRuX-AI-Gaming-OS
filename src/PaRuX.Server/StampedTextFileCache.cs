using System.Text;

namespace PaRuX.Server;

/// <summary>
/// Reads a small text file that changes only on a model swap (active role, active model path) without re-opening it
/// on every chat turn. A cached read is reused only while the file's size and last-write time are unchanged AND the
/// write is old enough that a second write could not share its timestamp (the same "racy timestamp" guard Git uses),
/// so a normal in-process rewrite can invalidate the display cache. This is not exact identity evidence:
/// warm reuse must use <see cref="ReadCurrent"/> instead. A missing or unreadable marker reads as null.
/// </summary>
internal sealed class StampedTextFileCache
{
    /// <summary>A file written more recently than this is re-read every time: a later write in the same clock tick would be invisible to the stamp.</summary>
    internal static readonly TimeSpan RacyWindow = TimeSpan.FromMilliseconds(250);

    // Covers a maximum-length Windows path encoded in UTF-8 with margin.
    private const int MaximumMarkerBytes = 128 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly object _gate = new();
    private string? _path;
    private long _ticks;
    private long _length;
    private string? _text;
    private bool _valid;

    internal string? Read(string path, DateTime? utcNow = null)
    {
        try
        {
            var info = new FileInfo(path);
            if (!TryGetStamp(info, out long ticks, out long length)) { lock (_gate) _valid = false; return null; }
            lock (_gate)
            {
                if (_valid && string.Equals(_path, path, StringComparison.Ordinal) && _ticks == ticks && _length == length)
                    return _text;
            }

            string? text = ReadExact(info, ticks, length);
            bool settled = text is not null && (utcNow ?? DateTime.UtcNow) - new DateTime(ticks, DateTimeKind.Utc) > RacyWindow;
            lock (_gate)
            {
                _valid = settled;
                _path = path;
                _ticks = ticks;
                _length = length;
                _text = text;
            }
            return text;
        }
        catch
        {
            lock (_gate) _valid = false;
            return null;
        }
    }

    /// <summary>Read the current bounded bytes, never trusting a cached size/mtime pair for routing.</summary>
    internal static string? ReadCurrent(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return TryGetStamp(info, out long ticks, out long length) ? ReadExact(info, ticks, length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool TryGetStamp(FileInfo info, out long ticks, out long length)
    {
        ticks = length = 0;
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            return false;
        length = info.Length;
        ticks = info.LastWriteTimeUtc.Ticks;
        return length is > 0 and <= MaximumMarkerBytes;
    }

    private static string? ReadExact(FileInfo info, long ticks, long length)
    {
        using var input = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 1);
        if (input.Length != length) return null;
        Span<byte> bytes = length <= 1024 ? stackalloc byte[(int)length] : new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) return null;
        info.Refresh();
        if (!TryGetStamp(info, out long finalTicks, out long finalLength) || finalTicks != ticks || finalLength != length)
            return null;

        var textBytes = bytes.StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf]) ? bytes[3..] : bytes;
        string text = StrictUtf8.GetString(textBytes).Trim();
        return text.Length == 0 || text.Any(char.IsControl) ? null : text;
    }
}
