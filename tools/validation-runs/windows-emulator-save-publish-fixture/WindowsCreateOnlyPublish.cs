using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

// Test-tool assembly only. These handles must be opened and retained by the
// fixture; this is not proof of a production user's approved folder identity.
internal static class WindowsCreateOnlyPublish
{
    private const uint GenericRead = 0x80000000, FileAddFile = 0x0002, Delete = 0x10000;
    private const uint OpenExisting = 3, OpenReparse = 0x00200000, BackupSemantics = 0x02000000;
    private const int FileRenameInformation = 10, BoundedFixtureSize = 4096;
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const uint FileNameOpenedWithVolumeGuid = 9;

    internal static SafeFileHandle Open(string path, bool directory)
    {
        var handle = CreateFileW(path, GenericRead | (directory ? FileAddFile : Delete),
            directory ? 3u : 1u, IntPtr.Zero, OpenExisting,
            OpenReparse | (directory ? BackupSemantics : 0), IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        handle.Dispose();
        throw error;
    }

    internal static FileIdentity Identity(SafeFileHandle handle, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out Info info))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        bool ordinary = (info.Attributes & 0x410) == (directory ? 0x10u : 0u);
        if (!ordinary || (!directory && info.LinkCount != 1))
            throw new IOException("Fixture handle identity is not a plain single-link file or directory as required.");

        var fileSystem = new StringBuilder(32);
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out uint volumeSerial,
            out _, out _, fileSystem, (uint)fileSystem.Capacity))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!fileSystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase) || info.VolumeSerial != volumeSerial)
            throw new IOException("The held handle did not identify the supported local NTFS volume.");

        var path = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, FileNameOpenedWithVolumeGuid);
        if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (length >= path.Capacity) throw new IOException("Fixture volume identity exceeds the read bound.");
        const string prefix = @"\\?\Volume{";
        string name = path.ToString();
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            name.Length <= prefix.Length + 37 || name[prefix.Length + 36] != '}' ||
            name[prefix.Length + 37] != '\\' ||
            !Guid.TryParseExact(name.AsSpan(prefix.Length, 36), "D", out Guid volume))
            throw new IOException("No local volume GUID was established from the retained handle.");
        return new(volume, info.VolumeSerial, ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }

    internal static byte[] Digest(SafeFileHandle handle)
    {
        long length = RandomAccess.GetLength(handle);
        if (length is < 1 or > BoundedFixtureSize) throw new IOException("Invalid fixture input size.");
        var bytes = new byte[(int)length];
        int count = 0;
        while (count < bytes.Length)
        {
            int read = RandomAccess.Read(handle, bytes.AsSpan(count), count);
            if (read == 0) throw new IOException("Fixture input was shortened.");
            count += read;
        }
        Span<byte> beyond = stackalloc byte[1];
        if (RandomAccess.Read(handle, beyond, count) != 0) throw new IOException("Fixture input grew.");
        return SHA256.HashData(bytes);
    }

    internal static void Publish(SafeFileHandle staged, SafeFileHandle destinationParent,
        string leaf, ReadOnlySpan<byte> expectedSha256, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        cancellationToken.ThrowIfCancellationRequested();
        if (!AllowedLeaf(leaf) || expectedSha256.Length != 32)
            throw new ArgumentException("Expected one bounded save fixture leaf and SHA-256.");

        bool stagedHeld = false, parentHeld = false;
        try
        {
            staged.DangerousAddRef(ref stagedHeld);
            destinationParent.DangerousAddRef(ref parentHeld);
            var stageId = Identity(staged, directory: false);
            var parentId = Identity(destinationParent, directory: true);
            if (stageId.Volume != parentId.Volume || stageId.VolumeSerial != parentId.VolumeSerial)
                throw new IOException("The held staging file and destination directory do not share a local volume.");
            if (!CryptographicOperations.FixedTimeEquals(Digest(staged), expectedSha256))
                throw new IOException("The held staged bytes no longer match the reviewed fixture digest.");

            byte[] request = BuildRenameBuffer(destinationParent.DangerousGetHandle(), leaf);
            cancellationToken.ThrowIfCancellationRequested();
            // No pathname fallback, FILE_RENAME_INFO_EX flags, or replace behavior.
            int ntStatus = NtSetInformationFile(staged, out _, request, (uint)request.Length, FileRenameInformation);
            if (ntStatus != 0)
            {
                int win32Error = ntStatus == StatusObjectNameCollision ? 183 : unchecked((int)RtlNtStatusToDosError(ntStatus));
                throw new Win32Exception(win32Error);
            }
            // No cancellation check after the commit point: it would lie about an applied rename.
        }
        finally
        {
            if (parentHeld) destinationParent.DangerousRelease();
            if (stagedHeld) staged.DangerousRelease();
        }
    }

    internal static void RemoveOwnFixture(SafeFileHandle file, ReadOnlySpan<byte> bytes)
    {
        _ = Identity(file, directory: false);
        if (!CryptographicOperations.FixedTimeEquals(Digest(file), SHA256.HashData(bytes)))
            throw new IOException("Fixture cleanup refused changed content.");
        // Test-fixture cleanup only, never used to publish or to recover a failed rename.
        byte disposition = 1;
        if (!SetFileInformationByHandle(file, 4, [disposition], 1))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static bool AllowedLeaf(string leaf) =>
        leaf.Length is > 5 and <= 48 && leaf.StartsWith("save-", StringComparison.Ordinal) &&
        leaf.AsSpan(5).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789-") == -1;

    internal static byte[] BuildRenameBuffer(IntPtr parent, string leaf)
    {
        if (parent == IntPtr.Zero || !AllowedLeaf(leaf)) throw new ArgumentException("Invalid fixture rename target.");
        int rootOffset = Marshal.OffsetOf<RenameLayout>(nameof(RenameLayout.Parent)).ToInt32();
        int lengthOffset = Marshal.OffsetOf<RenameLayout>(nameof(RenameLayout.NameLength)).ToInt32();
        int nameOffset = Marshal.OffsetOf<RenameLayout>(nameof(RenameLayout.FirstCharacter)).ToInt32();
        int nameLength = Encoding.Unicode.GetByteCount(leaf);
        var buffer = new byte[Math.Max(Marshal.SizeOf<RenameLayout>(), nameOffset + nameLength + sizeof(ushort))];
        // Zero-initialized buffer intentionally leaves ReplaceIfExists/flags = 0 and a terminal wide NUL.
        if (IntPtr.Size == 8) BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(rootOffset), parent.ToInt64());
        else BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(rootOffset), parent.ToInt32());
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(lengthOffset), nameLength);
        Encoding.Unicode.GetBytes(leaf, buffer.AsSpan(nameOffset));
        return buffer;
    }

    internal readonly record struct FileIdentity(Guid Volume, uint VolumeSerial, ulong Index);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Attributes, CreatedLow, CreatedHigh, ReadLow, ReadHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr volumeName, uint volumeNameLength,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder output, uint length, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] buffer, uint length);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock ioStatusBlock,
        byte[] fileInformation, uint length, int fileInformationClass);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
}
