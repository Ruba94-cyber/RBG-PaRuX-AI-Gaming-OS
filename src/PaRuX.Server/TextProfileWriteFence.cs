using System.Text;

namespace PaRuX.Server;

/// <summary>One Stable observation cannot survive a Core lane change or failed write.
/// This is not a permission grant, and clients must still verify the marker and exact launch.
/// </summary>
internal sealed class TextProfileWriteFence
{
    internal sealed class Stable { }

    private readonly object _writeGate = new();
    private Stable? _current = new();

    internal Stable? Observe() => Volatile.Read(ref _current);

    internal bool IsCurrent(Stable? observed) =>
        observed is not null && ReferenceEquals(observed, Observe());

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal void WriteMarker(string path, string requestedLane, Action write)
    {
        lock (_writeGate)
        {
            Stable? previous = Observe();
            bool wasStandard = requestedLane == "STANDARD" && ReadTextLane(path) == TextLane.Standard;
            bool retainedStandard = false;

            // No observation is current during a write. Automatic cold fallback can materialize
            // the standard default, or rewrite existing Standard, without changing lanes.
            Volatile.Write(ref _current, null);
            try
            {
                write();
                retainedStandard = wasStandard && ReadTextLane(path, allowAbsentDefault: false) == TextLane.Standard;
            }
            finally { Volatile.Write(ref _current, retainedStandard ? previous : new Stable()); }
        }
    }

    internal enum TextLane { Unavailable, Standard, Alternate }

    internal static TextLane ReadTextLane(string path, bool allowAbsentDefault = true)
    {
        try
        {
            // The marker is local routing state, not a redirected text source.
            // Check the leaf before opening it so a dangling link cannot become
            // the absent-marker case that deliberately defaults to Standard.
            const FileAttributes unsupported = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if ((File.GetAttributes(path) & unsupported) != 0) return TextLane.Unavailable;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int maxBytes = 32;
            Span<byte> buffer = stackalloc byte[maxBytes + 1];
            int count = stream.ReadAtLeast(buffer, buffer.Length, false);
            if (count == 0 || count > maxBytes) return TextLane.Unavailable;
            ReadOnlySpan<byte> stored = buffer[..count];
            if (stored.StartsWith("\uFEFF"u8)) stored = stored[3..];
            string value = StrictUtf8.GetString(stored).Trim();
            if (value.Equals("STANDARD", StringComparison.OrdinalIgnoreCase)) return TextLane.Standard;
            return value.Equals("UNCENSORED", StringComparison.OrdinalIgnoreCase)
                ? TextLane.Alternate : TextLane.Unavailable;
        }
        // A fresh installation has never saved a lane. A present but empty,
        // unreadable, malformed or unsupported choice must not become Standard.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return allowAbsentDefault ? TextLane.Standard : TextLane.Unavailable; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return TextLane.Unavailable; }
    }

}
