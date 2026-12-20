using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>A native file object observed through a retained read handle. Name, length and
/// timestamps are not object identity. This does not inspect the runtime's own open handles.</summary>
internal readonly record struct ExactCandidateFileId(ulong VolumeSerial, ulong IdLow, ulong IdHigh)
{
    internal static bool Same(ExactCandidateFileId? expected, ExactCandidateFileId? observed) =>
        expected is { IsKnown: true } && observed is { IsKnown: true } && expected == observed;

    private bool IsKnown => VolumeSerial != 0 && (IdLow != 0 || IdHigh != 0);
}

/// <summary>Mandatory before and after the Windows Standard exact-load path. The original
/// FileShare.Read lease remains owned by the caller through native start and verification.
/// Reopens are corroboration of that file, not proof of what a child loaded between samples.</summary>
internal static class ExactCandidateFileCustody
{
    internal const string Changed = "Exact Candidate file custody or reviewed admission changed; no substitute was authorized.";

    private const FileAttributes NonLocal = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;

    internal static bool IsEligibleLocalPath(string path)
    {
        if (!OperatingSystem.IsWindows() || !ExactTextModelProof.IsEligibleAbsolutePath(path)) return false;
        try
        {
            string? parent = Path.GetDirectoryName(path);
            string? root = Path.GetPathRoot(path);
            return root is { Length: 3 } && root[1] == ':' && new DriveInfo(root).DriveType == DriveType.Fixed
                && parent is not null && CorporatePackagePathObservation.InspectDirectoryChain(parent) == DirectoryObservation.Ordinary
                && (File.GetAttributes(path) & NonLocal) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    internal static ExactCandidateFileId? Read(FileStream stream, string expectedPath)
    {
        if (!OperatingSystem.IsWindows() || !ExactTextModelProof.SameAbsolutePath(stream.Name, expectedPath)) return null;
        try
        {
            SafeFileHandle handle = stream.SafeFileHandle;
            if (handle.IsClosed || handle.IsInvalid || GetFileType(handle) != 1 /* FILE_TYPE_DISK */
                || !ReadAttributes(handle, 9 /* FileAttributeTagInfo */, out var attributes, 8)
                || (attributes.Attributes & NonLocal) != 0
                || !ReadId(handle, 18 /* FileIdInfo */, out var id, 24))
                return null;
            var observed = new ExactCandidateFileId(id.VolumeSerial, id.IdLow, id.IdHigh);
            return ExactCandidateFileId.Same(observed, observed) ? observed : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException)
        { return null; }
    }

    internal static bool MatchesCurrentFile(FileStream retained, string path, ExactCandidateFileId expected,
        Func<FileStream?> reopen)
    {
        if (!IsEligibleLocalPath(path)) return false;
        using FileStream? current = reopen();
        return current is not null && MatchesPair(retained, current, path, expected);
    }

    internal static bool MatchesPair(FileStream retained, FileStream current, string path, ExactCandidateFileId expected) =>
        ExactCandidateFileId.Same(expected, Read(retained, path))
        && ExactCandidateFileId.Same(expected, Read(current, path));

    [StructLayout(LayoutKind.Sequential)]
    // https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info
    private struct NativeFileId
    {
        internal ulong VolumeSerial, IdLow, IdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTag
    {
        internal FileAttributes Attributes;
        internal uint Tag;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadId(SafeFileHandle file, int infoClass, out NativeFileId info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadAttributes(SafeFileHandle file, int infoClass, out FileAttributeTag info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);
}
