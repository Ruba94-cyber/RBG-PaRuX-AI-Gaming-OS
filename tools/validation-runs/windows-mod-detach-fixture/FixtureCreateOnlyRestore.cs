using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static partial class Fixture
{
    private const int FileRenameInformation = 10, FileExists = 80, AlreadyExists = 183;
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);

    private static void VerifyRestoreRoundTrip(HeldFixtureChain directory, string restoredName, string occupiedName,
        SafeFileHandle archive, byte[] digest, byte[] occupiedDigest,
        List<(string Path, byte[] Digest)> files, List<string> steps)
    {
        const string refusedStage = "occupied-stage.partial", readyStage = "restore-stage.partial";
        byte[] archiveBytes = ReadFixtureBytes(archive);
        Check(SHA256.HashData(archiveBytes).SequenceEqual(digest), "The held backup cannot supply the reviewed fixture bytes.");

        // Capture the ordinary occupied leaf's identity, then close that observation
        // handle. An open deny-delete handle must not provide the no-overwrite proof.
        var (beforeHandle, occupiedIdentity) = directory.OpenLeaf(occupiedName, Read);
        using (beforeHandle) ReviewHeldLeaf(directory, occupiedName, beforeHandle, occupiedIdentity, occupiedDigest);

        Create(Path.Combine(directory.AbsolutePath, refusedStage), archiveBytes, digest, files);
        var (blockedHandle, blockedIdentity) = directory.OpenLeaf(refusedStage, Read | Delete);
        using (blockedHandle)
        {
            int result = PublishFixtureLeaf(directory, blockedHandle, refusedStage, blockedIdentity, occupiedName, digest);
            Check(result is FileExists or AlreadyExists,
                $"Held-handle no-replace publication did not report an ordinary occupied destination: Win32 {result}.");
            ReviewHeldLeaf(directory, refusedStage, blockedHandle, blockedIdentity, digest);
            CheckReopenedLeaf(directory, occupiedName, occupiedIdentity, occupiedDigest);
        }
        RequiresError(Path.Combine(directory.AbsolutePath, restoredName), Read, 0, FileNotFound,
            "The occupied-destination trial unexpectedly changed the absent live name.");
        steps.Add("An occupied destination rejected create-only publication and preserved both its file and the staged bytes.");

        Create(Path.Combine(directory.AbsolutePath, readyStage), archiveBytes, digest, files);
        var (readyHandle, readyIdentity) = directory.OpenLeaf(readyStage, Read | Delete);
        using (readyHandle)
        {
            RequiresError(Path.Combine(directory.AbsolutePath, restoredName), Read, 0, FileNotFound,
                "The fixture restore target is no longer positively absent.");
            int result = PublishFixtureLeaf(directory, readyHandle, readyStage, readyIdentity, restoredName, digest);
            if (result != 0) throw new Win32Exception(result);
            var restoredIdentity = directory.VerifyLeaf(readyHandle, restoredName);
            Check(restoredIdentity.SameFile(readyIdentity) && DigestMatches(readyHandle, digest),
                "The restored name did not retain the held staging inode and reviewed bytes.");
        }

        RequiresError(Path.Combine(directory.AbsolutePath, readyStage), Read, 0, FileNotFound,
            "The original staging name was not positively absent after create-only publication.");
        var (reopened, reopenedIdentity) = directory.OpenLeaf(restoredName, Read);
        using (reopened)
        {
            Check(reopenedIdentity.SameFile(readyIdentity), "The restored name did not reopen the held staging file.");
            ReviewHeldLeaf(directory, restoredName, reopened, reopenedIdentity, digest);
        }
        CheckReopenedLeaf(directory, occupiedName, occupiedIdentity, occupiedDigest);
        steps.Add("Create-only round trip restored the original bytes at the absent live name with the exact new staging file identity.");
    }

    private static int PublishFixtureLeaf(HeldFixtureChain parent, SafeFileHandle staged, string stageName,
        HeldIdentity selected, string targetName, byte[] digest)
    {
        // Only these two literal routes exist in this disposable fixture.
        Check((stageName, targetName) is ("restore-stage.partial", "parux-owned.zip") or
            ("occupied-stage.partial", "unrelated.zip"), "The requested fixture rename is not an allowed owned leaf pair.");
        ReviewHeldLeaf(parent, stageName, staged, selected, digest);
        SafeFileHandle parentHandle = parent.DirectoryHandle;
        bool pinned = false;
        try
        {
            parentHandle.DangerousAddRef(ref pinned);
            byte[] request = BuildNoReplaceRenameBuffer(parentHandle.DangerousGetHandle(), targetName);
            parent.Recheck();
            // Do not retry with an absolute path or File.Move if the native operation is unsupported.
            int ntStatus = NtSetInformationFile(staged, out _, request, (uint)request.Length, FileRenameInformation);
            if (ntStatus == 0) return 0;
            return ntStatus == StatusObjectNameCollision ? AlreadyExists : unchecked((int)RtlNtStatusToDosError(ntStatus));
        }
        finally { if (pinned) parentHandle.DangerousRelease(); }
    }

    private static byte[] BuildNoReplaceRenameBuffer(IntPtr parent, string leaf)
    {
        Check(parent != IntPtr.Zero && IsOrdinaryLeaf(leaf), "The fixture rename needs a held parent and literal leaf.");
        int parentOffset = Marshal.OffsetOf<RenameLayout>(nameof(RenameLayout.Parent)).ToInt32();
        int nameLengthOffset = Marshal.OffsetOf<RenameLayout>(nameof(RenameLayout.NameLength)).ToInt32();
        int nameOffset = Marshal.OffsetOf<RenameLayout>(nameof(RenameLayout.FirstCharacter)).ToInt32();
        int length = Encoding.Unicode.GetByteCount(leaf);
        var buffer = new byte[Math.Max(Marshal.SizeOf<RenameLayout>(), nameOffset + length + sizeof(ushort))];
        // The zeroed first field is ReplaceIfExists = false. No other flags.
        if (IntPtr.Size == 8) BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(parentOffset), parent.ToInt64());
        else BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(parentOffset), parent.ToInt32());
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(nameLengthOffset), length);
        Encoding.Unicode.GetBytes(leaf, buffer.AsSpan(nameOffset));
        return buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameLayout
    {
        public uint ReplaceOrFlags;
        public IntPtr Parent;
        public uint NameLength;
        public ushort FirstCharacter;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock ioStatusBlock,
        byte[] data, uint size, int fileInformationClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
}
