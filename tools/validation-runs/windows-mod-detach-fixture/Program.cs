using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

return Fixture.Run(args);

internal static class Fixture
{
    private const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x00010000;
    private const uint ShareRead = 1, AllShare = 7, OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const uint DirectoryAttribute = 0x10, ReparsePointAttribute = 0x400;
    private const int FileNotFound = 2, SharingViolation = 32, FileDispositionInfo = 4;

    public static int Run(string[] args)
    {
        var steps = new List<string>();
        if (args.Length != 1 || args[0] != "--run-disposable-fixture")
        {
            Report("NOT RUN", "Pass exactly --run-disposable-fixture; paths and other arguments are not accepted.", steps);
            return 2;
        }
        if (!OperatingSystem.IsWindows())
        {
            Report("NOT RUN", "Native Windows is required; no fixture files were created.", steps);
            return 2;
        }

        try
        {
            if (!HasSupportedTemp())
            {
                Report("NOT RUN", "A local fixed NTFS temp directory with no reparse ancestry is required.", steps);
                return 2;
            }
            Execute(steps);
            Report("PASS", "Only this disposable native fixture passed.", steps);
            return 0;
        }
        catch (Exception error)
        {
            string outcome = error switch
            {
                CheckFailed check => check.Message,
                Win32Exception native => $"Win32 error {native.NativeErrorCode}",
                _ => error.GetType().Name
            };
            Report("FAIL", outcome, steps);
            return 1;
        }
    }

    private static void Report(string status, string detail, List<string> steps) =>
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            scope = "windows-mod-detach-disposable-fixture",
            status, detail, steps,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.OSArchitecture.ToString()
        }));

    private static bool HasSupportedTemp()
    {
        string temp = Path.GetFullPath(Path.GetTempPath());
        string? root = Path.GetPathRoot(temp);
        if (root is not { Length: 3 } || root[1] != ':' || root[2] != '\\') return false;
        var drive = new DriveInfo(root);
        return drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS" && PlainDirectoryAncestry(temp);
    }

    private static bool PlainDirectoryAncestry(string path)
    {
        for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static void Execute(List<string> steps)
    {
        string root = Directory.CreateTempSubdirectory("parux-detach-fixture-").FullName;
        string mods = Path.Combine(root, "fixture-mods");
        string recovery = Path.Combine(root, "fixture-private");
        string live = Path.Combine(mods, "parux-owned.zip");
        string archive = Path.Combine(recovery, "recovery.inactive-backup");
        string sibling = Path.Combine(mods, "unrelated.zip");
        var dirs = new List<string> { root };
        var files = new List<(string Path, byte[] Digest)>();
        try
        {
            Check(PlainDirectoryAncestry(root), "Fixture root was not a plain directory.");
            using var rootPin = PinDirectory(root);
            Directory.CreateDirectory(mods);
            dirs.Add(mods);
            Directory.CreateDirectory(recovery);
            dirs.Add(recovery);
            using var modsPin = PinDirectory(mods);
            using var recoveryPin = PinDirectory(recovery);

            byte[] data = MakeZip("owned inert data fixture"u8);
            byte[] unrelatedData = MakeZip("unrelated inert data fixture"u8);
            byte[] digest = SHA256.HashData(data), unrelatedDigest = SHA256.HashData(unrelatedData);
            Create(live, data, digest, files);
            Create(archive, data, digest, files);
            Create(sibling, unrelatedData, unrelatedDigest, files);

            NativeFileInfo archivalInfo;
            using (var archivalHandle = OpenChecked(archive, Read))
            using (var archivalStream = new FileStream(archivalHandle, FileAccess.Read))
            {
                archivalInfo = ReadInfo(archivalHandle);
                using (var liveHandle = OpenChecked(live, Read | Delete))
                using (var liveStream = new FileStream(liveHandle, FileAccess.Read))
                {
                    var liveInfo = ReadInfo(liveHandle);
                    Check(liveInfo.Volume == archivalInfo.Volume &&
                        (liveInfo.IndexHigh, liveInfo.IndexLow) != (archivalInfo.IndexHigh, archivalInfo.IndexLow),
                        "Fixture backup was not a distinct file on the expected NTFS volume.");
                    Check(Matches(archivalStream, digest) && Matches(liveStream, digest),
                        "The two held fixture digests did not match.");
                    steps.Add("Held regular single-link live and backup files are distinct and match SHA-256.");

                    RequiresError(root, Delete, BackupSemantics, SharingViolation, "Fixture root delete access was not share-denied.");
                    RequiresError(mods, Delete, BackupSemantics, SharingViolation, "Fixture mod parent delete access was not share-denied.");
                    RequiresError(recovery, Delete, BackupSemantics, SharingViolation, "Fixture recovery parent delete access was not share-denied.");
                    foreach (string path in new[] { live, archive })
                    {
                        RequiresError(path, Write, 0, SharingViolation, "A competing write open was not share-denied.");
                        RequiresError(path, Delete, 0, SharingViolation, "A competing delete/rename access open was not share-denied.");
                    }
                    steps.Add("Held fixture directory and file handles refused competing delete access; file write access was also refused.");

                    byte disposition = 1; // Windows FILE_DISPOSITION_INFO contains one BOOLEAN.
                    if (!SetFileInformationByHandle(liveHandle, FileDispositionInfo, ref disposition, 1))
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
                RequiresError(live, Read, 0, FileNotFound, "Closing the disposed handle did not give positive absence at the live fixture name.");
                Check(SHA256.HashData(File.ReadAllBytes(sibling)).SequenceEqual(unrelatedDigest),
                    "Unrelated fixture changed.");
                archivalStream.Position = 0;
                Check(Matches(archivalStream, digest), "Held independent recovery content changed.");
            }
            using var reopenedBackup = OpenChecked(archive, Read);
            using var reopenedStream = new FileStream(reopenedBackup, FileAccess.Read);
            var reopenedInfo = ReadInfo(reopenedBackup);
            Check((reopenedInfo.Volume, reopenedInfo.IndexHigh, reopenedInfo.IndexLow) ==
                (archivalInfo.Volume, archivalInfo.IndexHigh, archivalInfo.IndexLow) && Matches(reopenedStream, digest),
                "Independent backup identity or contents at its original name changed.");
            steps.Add("Exact handle disposition removed only the original live name; backup and unrelated ZIP bytes remained.");
        }
        finally
        {
            // Known, digest-matching regular fixture entries only; no recursive deletion.
            // A changed/unknown file is never cleaned up here, and prevents PASS.
            foreach (var file in files)
            {
                string parent = Path.GetDirectoryName(file.Path)!;
                Check(PlainDirectoryAncestry(parent), "Fixture cleanup found changed parent ancestry.");
                using var rootPin = PinDirectory(root);
                using var parentPin = PinDirectory(parent);
                using var handle = OpenNative(file.Path, Read | Delete, 0);
                int error = Marshal.GetLastPInvokeError();
                if (handle.IsInvalid && error == FileNotFound) continue;
                if (handle.IsInvalid) throw new Win32Exception(error);
                using var stream = new FileStream(handle, FileAccess.Read);
                Check(IsRegular(ReadInfo(handle)) && Matches(stream, file.Digest), "Fixture cleanup found changed contents; it refused to remove them.");
                byte disposition = 1;
                if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref disposition, 1))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            foreach (string path in dirs.AsEnumerable().Reverse())
            {
                Check(PlainDirectoryAncestry(path), "Fixture cleanup found a changed directory.");
                Directory.Delete(path, recursive: false);
            }
        }
    }

    private static void Create(string path, byte[] bytes, byte[] digest, List<(string, byte[])> files)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
        files.Add((path, digest));
    }

    private static byte[] MakeZip(ReadOnlySpan<byte> contents)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("fixture.txt").Open())
            entry.Write(contents);
        return memory.ToArray();
    }

    private static bool Matches(FileStream stream, byte[] digest) =>
        stream.Length is > 0 and <= 4096 && SHA256.HashData(stream).SequenceEqual(digest);

    private static SafeFileHandle PinDirectory(string path) => OpenChecked(path, Read, directory: true);

    private static SafeFileHandle OpenChecked(string path, uint access, bool directory = false)
    {
        var handle = OpenNative(path, access, directory ? BackupSemantics : 0, ShareRead);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var info = ReadInfo(handle);
            Check(directory ? (info.Attributes & (DirectoryAttribute | ReparsePointAttribute)) == DirectoryAttribute : IsRegular(info),
                "Fixture entry was not a plain directory or an unlinked regular file as expected.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static bool IsRegular(NativeFileInfo info) =>
        (info.Attributes & (DirectoryAttribute | ReparsePointAttribute)) == 0 && info.LinkCount == 1;

    private static NativeFileInfo ReadInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return info;
    }

    private static void RequiresError(string path, uint access, uint flags, int expected, string message)
    {
        using var handle = OpenNative(path, access, flags);
        int error = Marshal.GetLastPInvokeError();
        Check(handle.IsInvalid && error == expected, $"{message} Expected {expected}, observed {(handle.IsInvalid ? error : 0)}.");
    }

    private static SafeFileHandle OpenNative(string path, uint access, uint flags, uint share = AllShare) =>
        CreateFileW(path, access, share, IntPtr.Zero, OpenExisting, flags | OpenReparsePoint, IntPtr.Zero);

    private static void Check(bool passed, string error)
    {
        if (!passed) throw new CheckFailed(error);
    }

    private sealed class CheckFailed(string reason) : Exception(reason);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh;
        public uint Volume, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out NativeFileInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte info, uint size);
}
