using System;
using System.IO;
using System.Linq;

namespace PaRuX.Services;

/// <summary>Corporate reference handoff preflight. It is not a content hash,
/// native file identity, atomic shell binding, or network confinement.</summary>
internal static class CorporateDocumentHandoff
{
    // Match the existing private narration read policy's cloud-recall flags.
    private const FileAttributes RefusedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline
        | FileAttributes.Device | (FileAttributes)0x00440000;

    internal sealed record Review(string Path, DriveType Drive, FileStamp Stamp);
    internal readonly record struct FileStamp(long Length, long LastWriteTicks, long CreationTicks);

    // Check literal shape and allowed formats before any drive or path probes.
    internal static bool CanReview(string? path)
    {
        if (path is not { Length: > 4 and <= 1024 } || !char.IsAsciiLetter(path[0])
            || path[1] != ':' || path[2] != '\\'
            || path[3..].Any(c => c is '/' or ':' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(c)))
            return false;

        string[] components = path[3..].Split('\\');
        if (components.Any(segment => segment.Length == 0 || segment[^1] is ' ' or '.' || IsReserved(segment)))
            return false;

        return Path.GetExtension(components[^1]).ToLowerInvariant() is
            ".pdf" or ".txt" or ".md" or ".csv" or ".docx" or ".xlsx" or ".pptx";
    }

    private static bool IsReserved(string segment)
    {
        string stem = segment.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³';
    }

    internal static Review? Observe(string? path, Func<string, DriveType> driveType,
        Func<string, FileAttributes> attributes, Func<string, FileStamp> stamp)
    {
        if (!CanReview(path)) return null;
        string original = path!;
        string root = original[..3];
        try
        {
            DriveType drive = driveType(root);
            if (drive is not (DriveType.Fixed or DriveType.Removable)) return null;

            string[] parts = original[3..].Split('\\');
            bool OrdinaryPath()
            {
                string prefix = root;
                if (!IsOrdinary(attributes(prefix), directory: true)) return false;
                for (int i = 0; i < parts.Length; i++)
                {
                    prefix = i == 0 ? prefix + parts[i] : prefix + "\\" + parts[i];
                    if (!IsOrdinary(attributes(prefix), directory: i < parts.Length - 1)) return false;
                }
                return true;
            }

            if (!OrdinaryPath()) return null;
            FileStamp observed = stamp(original);
            if (observed.Length < 0 || observed.LastWriteTicks <= 0 || observed.CreationTicks <= 0
                || driveType(root) != drive || !OrdinaryPath())
                return null;
            return new Review(original, drive, observed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsOrdinary(FileAttributes value, bool directory) =>
        (value & RefusedAttributes) == 0 && ((value & FileAttributes.Directory) != 0) == directory;
}
