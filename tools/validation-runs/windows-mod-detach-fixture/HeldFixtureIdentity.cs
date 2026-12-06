using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static partial class Fixture
{
    private const uint VolumeNameGuid = 1; // FILE_NAME_NORMALIZED is the default (zero).
    private const int MaxFixturePath = 1024, MaxFixtureBytes = 4096;

    private readonly record struct HeldIdentity(string FinalName, uint VolumeSerial, ulong FileId)
    {
        internal bool SameFile(HeldIdentity other) =>
            VolumeSerial == other.VolumeSerial && FileId == other.FileId;
    }

    private sealed class HeldFixtureChain : IDisposable
    {
        private readonly List<(SafeFileHandle Handle, HeldIdentity Identity)> _pins = [];
        internal string AbsolutePath { get; }
        internal HeldIdentity Tail => _pins[^1].Identity;
        internal SafeFileHandle DirectoryHandle => _pins[^1].Handle;

        internal HeldFixtureChain(string path, string? ownRoot = null)
        {
            AbsolutePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string normalizedOwnRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownRoot ?? AbsolutePath));
            string? root = Path.GetPathRoot(AbsolutePath);
            if (root is not { Length: 3 } || root[1] != ':' || root[2] != '\\' ||
                !char.IsAsciiLetter(root[0]) || AbsolutePath.Length > MaxFixturePath ||
                new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new CheckFailed("The fixture path did not use a supported fixed drive.");

            try
            {
                Add(root, expected: null, allowAllShare: true);
                string current = root;
                if (AbsolutePath.Length > root.Length)
                    foreach (string child in AbsolutePath[root.Length..].Split('\\'))
                    {
                        current = Path.Combine(current, child);
                        bool isSharedOsAncestor = current.Length < normalizedOwnRoot.Length;
                        Add(current, JoinName(Tail.FinalName, child), allowAllShare: isSharedOsAncestor);
                    }
                Recheck();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Add(string path, string? expected, bool allowAllShare)
        {
            var handle = PinDirectory(path, allowAllShare);
            try
            {
                var identity = HeldInfo(handle, directory: true);
                if (expected == null)
                {
                    Check(IsVolumeRoot(identity.FinalName), "The opened drive root did not resolve to one volume GUID root.");
                }
                else
                {
                    Check(identity.VolumeSerial == Tail.VolumeSerial &&
                        string.Equals(identity.FinalName, expected, StringComparison.OrdinalIgnoreCase),
                        "A held directory did not resolve below its held parent.");
                }
                _pins.Add((handle, identity));
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal void Recheck()
        {
            foreach (var (handle, original) in _pins)
                Check(HeldInfo(handle, directory: true) == original, "A held ancestor no longer matched its opening identity.");
        }

        internal (SafeFileHandle Handle, HeldIdentity Identity) OpenLeaf(string leaf, uint access)
        {
            Check(IsOrdinaryLeaf(leaf), "The fixture requested a non-leaf.");
            Recheck();
            var handle = OpenChecked(Path.Combine(AbsolutePath, leaf), access);
            try { return (handle, VerifyLeaf(handle, leaf)); }
            catch { handle.Dispose(); throw; }
        }

        internal HeldIdentity VerifyLeaf(SafeFileHandle handle, string leaf)
        {
            var identity = HeldInfo(handle, directory: false);
            Check(identity.VolumeSerial == Tail.VolumeSerial && string.Equals(
                identity.FinalName, JoinName(Tail.FinalName, leaf), StringComparison.OrdinalIgnoreCase),
                "A held fixture file did not resolve to the exact name under its held parent.");
            return identity;
        }

        public void Dispose()
        {
            for (int i = _pins.Count - 1; i >= 0; --i) _pins[i].Handle.Dispose();
            _pins.Clear();
        }
    }

    private static bool IsOrdinaryLeaf(string value) => value.Length is > 0 and <= 100 &&
        value is not ("." or "..") && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string JoinName(string parent, string leaf) => parent.EndsWith('\\') ? parent + leaf : parent + "\\" + leaf;

    private static bool IsVolumeRoot(string name)
    {
        const string prefix = @"\\?\Volume{";
        return name.Length == prefix.Length + 38 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            name[prefix.Length + 36] == '}' && name[^1] == '\\' &&
            Guid.TryParseExact(name.AsSpan(prefix.Length, 36), "D", out _);
    }

    private static HeldIdentity HeldInfo(SafeFileHandle handle, bool directory, int expectedLinks = 1)
    {
        var info = ReadInfo(handle);
        Check(directory
                ? (info.Attributes & (DirectoryAttribute | ReparsePointAttribute)) == DirectoryAttribute
                : (info.Attributes & (DirectoryAttribute | ReparsePointAttribute | 0x40 /* device */)) == 0 &&
                    info.LinkCount == expectedLinks,
            "A retained handle is not an ordinary fixture entry with the required link count.");

        var fileSystem = new StringBuilder(32);
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out uint serial, out _, out _,
            fileSystem, (uint)fileSystem.Capacity))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        Check(fileSystem.ToString() == "NTFS" && serial == info.Volume, "A retained handle was not on supported NTFS.");

        var path = new StringBuilder(MaxFixturePath);
        uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, VolumeNameGuid);
        if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        Check(length < path.Capacity, "The fixture's final path exceeded its identity bound.");
        return new(path.ToString(), serial, ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }

    private static bool DigestMatches(SafeFileHandle handle, byte[] expected) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(ReadFixtureBytes(handle)), expected);

    private static byte[] ReadFixtureBytes(SafeFileHandle handle)
    {
        long size = RandomAccess.GetLength(handle);
        Check(size is > 0 and <= MaxFixtureBytes, "A retained fixture file was outside its byte limit.");
        var bytes = new byte[(int)size];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int received = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            Check(received > 0, "A retained fixture file was shortened.");
            offset += received;
        }
        Span<byte> extra = stackalloc byte[1];
        Check(RandomAccess.Read(handle, extra, offset) == 0, "A retained fixture file grew.");
        return bytes;
    }

    private static void ReviewHeldLeaf(HeldFixtureChain parent, string leaf, SafeFileHandle handle,
        HeldIdentity selected, byte[] digest)
    {
        parent.Recheck();
        Check(parent.VerifyLeaf(handle, leaf) == selected && DigestMatches(handle, digest) &&
            parent.VerifyLeaf(handle, leaf) == selected, "Held fixture identity or digest did not match selection.");
    }

    private static void RequireRefusal(Action attempt, string detail)
    {
        try { attempt(); }
        catch (CheckFailed) { return; }
        throw new CheckFailed(detail);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName,
        uint volumeNameLength, out uint serial, out uint maxComponent, out uint flags,
        StringBuilder fileSystem, uint fileSystemLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);
}
