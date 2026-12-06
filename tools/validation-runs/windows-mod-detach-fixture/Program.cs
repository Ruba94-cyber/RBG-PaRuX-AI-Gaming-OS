using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

return Fixture.Run(args);

internal static partial class Fixture
{
    private const uint Read = 0x80000000, Write = 0x40000000, FileAddFile = 0x0002, Delete = 0x00010000;
    private const uint ShareRead = 1, ShareReadWrite = 3, AllShare = 7, OpenExisting = 3;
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
        const string liveName = "parux-owned.zip", backupName = "recovery.inactive-backup",
            receiptName = "synthetic-receipt.json", siblingName = "unrelated.zip", twinName = "same-bytes.zip";
        string live = Path.Combine(mods, liveName);
        string archive = Path.Combine(recovery, backupName);
        string receipt = Path.Combine(recovery, receiptName);
        string sibling = Path.Combine(mods, siblingName);
        string twin = Path.Combine(mods, twinName);
        var dirs = new List<string> { root };
        var files = new List<(string Path, byte[] Digest)>();
        try
        {
            using var rootChain = new HeldFixtureChain(root, root);
            Directory.CreateDirectory(mods);
            dirs.Add(mods);
            Directory.CreateDirectory(recovery);
            dirs.Add(recovery);
            using var modsChain = new HeldFixtureChain(mods, root);
            using var recoveryChain = new HeldFixtureChain(recovery, root);

            byte[] data = MakeZip("owned inert data fixture"u8);
            byte[] unrelatedData = MakeZip("unrelated inert data fixture"u8);
            byte[] receiptData = "{\"scope\":\"disposable fixture only\"}"u8.ToArray();
            byte[] digest = SHA256.HashData(data), unrelatedDigest = SHA256.HashData(unrelatedData),
                receiptDigest = SHA256.HashData(receiptData);
            Create(live, data, digest, files);
            Create(archive, data, digest, files);
            Create(receipt, receiptData, receiptDigest, files);
            Create(sibling, unrelatedData, unrelatedDigest, files);
            Create(twin, data, digest, files);

            CheckOwnedHardLinkRefusal(modsChain, siblingName, unrelatedDigest);
            var (archiveHandle, archiveIdentity) = recoveryChain.OpenLeaf(backupName, Read);
            using (archiveHandle)
            {
                var (receiptHandle, receiptIdentity) = recoveryChain.OpenLeaf(receiptName, Read);
                using (receiptHandle)
                {
                    var (liveHandle, liveIdentity) = modsChain.OpenLeaf(liveName, Read | Delete);
                    using (liveHandle)
                    {
                        Check(liveIdentity.VolumeSerial == archiveIdentity.VolumeSerial &&
                            archiveIdentity.VolumeSerial == receiptIdentity.VolumeSerial &&
                            !liveIdentity.SameFile(archiveIdentity) && !liveIdentity.SameFile(receiptIdentity) &&
                            !archiveIdentity.SameFile(receiptIdentity), "The fixture live, backup and receipt were not independent.");
                        ReviewHeldLeaf(modsChain, liveName, liveHandle, liveIdentity, digest);
                        ReviewHeldLeaf(recoveryChain, backupName, archiveHandle, archiveIdentity, digest);
                        ReviewHeldLeaf(recoveryChain, receiptName, receiptHandle, receiptIdentity, receiptDigest);
                        steps.Add("Pinned every ordinary fixture ancestor; live ZIP, separate backup and receipt matched exact held identities and SHA-256.");

                        var wrongDigest = (byte[])digest.Clone();
                        wrongDigest[0] ^= 1;
                        RequireRefusal(() => ReviewHeldLeaf(modsChain, liveName, liveHandle, liveIdentity, wrongDigest),
                            "The fixture accepted a wrong digest.");
                        var (twinHandle, twinIdentity) = modsChain.OpenLeaf(twinName, Read);
                        using (twinHandle)
                        {
                            Check(!twinIdentity.SameFile(liveIdentity) && DigestMatches(twinHandle, digest),
                                "Stale selection fixture must have identical bytes and a distinct file ID.");
                            RequireRefusal(() => ReviewHeldLeaf(modsChain, liveName, liveHandle,
                                liveIdentity with { FileId = twinIdentity.FileId }, digest),
                                "The fixture accepted a stale selection ID with identical bytes.");
                        }
                        RequireRefusal(() => modsChain.VerifyLeaf(liveHandle, twinName),
                            "The fixture accepted a different held leaf name.");
                        steps.Add("Wrong digest, stale same-byte file ID, wrong leaf and an owned hard-linked alias refused.");

                        foreach (string dir in new[] { root, mods, recovery })
                            RequiresError(dir, Delete, BackupSemantics, SharingViolation,
                                "A retained fixture directory permitted competing delete access.");
                        foreach (string path in new[] { live, archive, receipt })
                        {
                            RequiresError(path, Write, 0, SharingViolation, "A competing write open was not share-denied.");
                            RequiresError(path, Delete, 0, SharingViolation, "A competing delete/rename access open was not share-denied.");
                        }
                        steps.Add("Held directory and file handles refused competing delete access; file write access was also refused.");

                        rootChain.Recheck();
                        ReviewHeldLeaf(recoveryChain, backupName, archiveHandle, archiveIdentity, digest);
                        ReviewHeldLeaf(recoveryChain, receiptName, receiptHandle, receiptIdentity, receiptDigest);
                        ReviewHeldLeaf(modsChain, liveName, liveHandle, liveIdentity, digest);
                        SetFixtureDisposition(liveHandle);
                    }

                    modsChain.Recheck();
                    RequiresError(live, Read, 0, FileNotFound, "The exact held live leaf was not positively absent after disposition.");
                    CheckReopenedLeaf(recoveryChain, backupName, archiveIdentity, digest);
                    CheckReopenedLeaf(recoveryChain, receiptName, receiptIdentity, receiptDigest);
                    steps.Add("Exact held-handle disposition removed only the live name; independent backup and receipt remained.");
                    VerifyRestoreRoundTrip(modsChain, liveName, siblingName, archiveHandle, digest, unrelatedDigest, files, steps);
                    CheckReopenedLeaf(recoveryChain, backupName, archiveIdentity, digest);
                    CheckReopenedLeaf(recoveryChain, receiptName, receiptIdentity, receiptDigest);
                    Check(SHA256.HashData(File.ReadAllBytes(sibling)).SequenceEqual(unrelatedDigest), "Unrelated fixture changed.");
                    Check(SHA256.HashData(File.ReadAllBytes(twin)).SequenceEqual(digest), "Unrelated matching-bytes fixture changed.");
                }
            }
            steps.Add("The complete disposable round trip left the independent backup, receipt and unrelated ZIPs unchanged.");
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

    private static void CheckReopenedLeaf(HeldFixtureChain chain, string leaf, HeldIdentity expected, byte[] digest)
    {
        var (handle, _) = chain.OpenLeaf(leaf, Read);
        using (handle) ReviewHeldLeaf(chain, leaf, handle, expected, digest);
    }

    // Only a second name of an already-created inert file in this fixture's own directory.
    private static void CheckOwnedHardLinkRefusal(HeldFixtureChain chain, string original, byte[] digest)
    {
        const string alias = "owned-fixture-link.zip";
        var (originalHandle, originalIdentity) = chain.OpenLeaf(original, Read);
        using (originalHandle) ReviewHeldLeaf(chain, original, originalHandle, originalIdentity, digest);
        string aliasPath = Path.Combine(chain.AbsolutePath, alias);
        if (!CreateHardLinkW(aliasPath, Path.Combine(chain.AbsolutePath, original), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        try
        {
            RequireRefusal(() =>
            {
                var (admitted, _) = chain.OpenLeaf(alias, Read);
                admitted.Dispose();
            }, "A hard-linked fixture alias was admitted as single-link.");
        }
        finally
        {
            // Negative-test cleanup only: positively two names for this owned original,
            // exact fixture alias, same ID and digest; no path-based delete fallback.
            chain.Recheck();
            using var handle = OpenNative(aliasPath, Read | Delete, 0, ShareRead);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var identity = HeldInfo(handle, directory: false, expectedLinks: 2);
            Check(identity.SameFile(originalIdentity) &&
                string.Equals(identity.FinalName, JoinName(chain.Tail.FinalName, alias), StringComparison.OrdinalIgnoreCase) &&
                DigestMatches(handle, digest), "Fixture alias cleanup did not match the created alias.");
            SetFixtureDisposition(handle);
        }
        RequiresError(aliasPath, Read, 0, FileNotFound, "The fixture alias was not removed by exact handle.");
        CheckReopenedLeaf(chain, original, originalIdentity, digest);
    }

    private static void SetFixtureDisposition(SafeFileHandle handle)
    {
        byte disposition = 1; // Windows FILE_DISPOSITION_INFO is one BOOLEAN.
        if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref disposition, 1))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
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

    private static SafeFileHandle PinDirectory(string path, bool allowAllShare = false) =>
        OpenChecked(path, allowAllShare ? Read : (Read | FileAddFile), directory: true, shareOverride: allowAllShare ? AllShare : ShareReadWrite);

    private static SafeFileHandle OpenChecked(string path, uint access, bool directory = false, uint? shareOverride = null)
    {
        var handle = OpenNative(path, access, directory ? BackupSemantics : 0, shareOverride ?? ShareRead);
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
