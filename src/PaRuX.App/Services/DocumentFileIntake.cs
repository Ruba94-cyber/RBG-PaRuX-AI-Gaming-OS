using System;
using System.Collections.Generic;
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace PaRuX.Services;

internal enum DocumentFileIndexRequest { NotConfirmed, CollectionDisabled, Acknowledged }

internal sealed class DocumentFileImportVisit
{
    private readonly object _publicationGate = new();
    private long _epoch;

    internal Lease Capture() => new(this, Interlocked.Read(ref _epoch));

    internal void Retire()
    {
        lock (_publicationGate) Interlocked.Increment(ref _epoch);
    }

    internal sealed class Lease(DocumentFileImportVisit owner, long epoch)
    {
        internal bool IsCurrent() => epoch == Interlocked.Read(ref owner._epoch);

        internal bool TryPublish(Action publish)
        {
            lock (owner._publicationGate)
            {
                if (!IsCurrent()) return false;
                publish();
                return true;
            }
        }
    }
}

internal readonly record struct DocumentFileIntakeResult(int Copied, int Skipped, int Reused = 0)
{
    internal bool HasCollectionFiles => Copied > 0 || Reused > 0;

    internal string Summary(DocumentFileIndexRequest state, bool italian)
    {
        string T(string en, string it) => italian ? it : en;
        string initial = Copied.ToString(CultureInfo.CurrentCulture) + T(
            " file(s) copied into “dropped-documents”.", " file copiati in “dropped-documents”.");
        if (Reused > 0)
        {
            string existing = Reused.ToString(CultureInfo.CurrentCulture) + T(
                " identical file(s) already in the collection and reused.", " file identici già nella raccolta e riutilizzati.");
            initial = Copied == 0 ? existing : initial + " " + existing;
        }
        initial += T(" Originals were not changed.", " Gli originali non sono stati modificati.");
        string index = state switch
        {
            DocumentFileIndexRequest.Acknowledged => T(
                " The indexing request was acknowledged. Wait for the folder status before searching.",
                " La richiesta di indicizzazione è stata ricevuta. Attendi lo stato della cartella prima di cercare."),
            DocumentFileIndexRequest.CollectionDisabled => T(
                " The collection is disabled for Chat and indexing was not requested.",
                " La raccolta è disattivata per la Chat e non è stata richiesta l’indicizzazione."),
            _ => T(
                " Indexing was not confirmed. Check the folder before retrying.",
                " L’indicizzazione non è stata confermata. Controlla la cartella prima di riprovare.")
        };
        return initial + index + (Skipped == 0 ? string.Empty : " " + Skipped.ToString(CultureInfo.CurrentCulture)
            + T(" file(s) skipped.", " file ignorati."));
    }
}

internal static class DocumentFileIntake
{
    private const FileAttributes Unavailable = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device
        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    internal const long MaximumBytes = 4L * 1024 * 1024 * 1024;
    private const int CopyBufferSize = 64 * 1024;
    private const int MaximumNameAttempts = 1000;

    internal static DocumentFileIntakeResult Stage(IReadOnlyList<string> selected, string destination,
        DocumentFileImportVisit.Lease visit)
    {
        int copied = 0, skipped = 0, reused = 0;
        foreach (string path in selected)
        {
            if (!visit.IsCurrent()) break;
            string? ownedStage = null;
            try
            {
                if (AttachmentDropPolicy.Classify(path, false) != DroppedKind.Document
                    || !IsOrdinaryPath(path, directory: false))
                { skipped++; continue; }

                // Windows verifies the final normalized path of this very handle
                // before reading bytes, and the handle denies write/delete sharing.
                using var source = OpenSource(path);
                long length = source.Length;
                string name = Path.GetFileName(path);
                var item = new DroppedItem(name, false, length, false);
                if (AttachmentDropPolicy.Plan(new[] { item }, DropTarget.Knowledge).Accepted.Count != 1)
                { skipped++; continue; }

                if (!visit.IsCurrent()) break;
                if (!EnsureOrdinaryDirectory(destination, visit.IsCurrent)
                    || Path.GetDirectoryName(destination) is not { } stageDirectory)
                { skipped++; continue; }

                // An exact retry can reuse only the existing primary file.
                // Never scan other collection entries or trust a filename match.
                if (TryReusePrimary(source, length, Path.Combine(destination, name), visit, () => reused++))
                    continue;
                if (!visit.IsCurrent()) break;

                // A partial copy is never visible in the indexed collection.
                string stagePath = Path.Combine(stageDirectory, ".parux-intake-" + Guid.NewGuid().ToString("N") + ".tmp");
                if (OperatingSystem.IsWindows())
                {
                    using var stage = OpenWindowsStage(stagePath);
                    bool published = false;
                    try
                    {
                        VerifyWindowsHandle(stage.SafeFileHandle, stagePath);
                        if (!CopyExactly(source, stage, length, visit.IsCurrent)) { skipped++; continue; }
                        stage.Flush(flushToDisk: true);
                        if (source.Length != length) { skipped++; continue; }
                        published = visit.TryPublish(() => PublishCopy(stagePath, destination, name, stage.SafeFileHandle));
                        if (!published) break;
                    }
                    finally
                    {
                        if (!published)
                            _ = SetFileInformationByHandle(stage.SafeFileHandle, 4 /* FileDispositionInfo */, [1], 1);
                    }
                }
                else
                {
                    using (var stage = new FileStream(stagePath, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, CopyBufferSize, FileOptions.SequentialScan))
                    {
                        ownedStage = stagePath;
                        if (!CopyExactly(source, stage, length, visit.IsCurrent)) { skipped++; continue; }
                        stage.Flush(flushToDisk: true);
                    }
                    if (source.Length != length) { skipped++; continue; }
                    if (!visit.TryPublish(() => PublishCopy(stagePath, destination, name, null))) break;
                    ownedStage = null;
                }
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { skipped++; }
            finally
            {
                if (ownedStage is not null)
                {
                    try
                    {
                        // A missing or redirected parent is not authority to clean a different tree.
                        if (IsOrdinaryPath(ownedStage, directory: false)) File.Delete(ownedStage);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    { }
                }
            }
        }
        return new(copied, skipped, reused);
    }

    private static bool TryReusePrimary(FileStream source, long length, string candidate,
        DocumentFileImportVisit.Lease visit, Action accept)
    {
        if (!visit.IsCurrent()) return false;
        try
        {
            if (!IsOrdinaryPath(candidate, directory: false)) return false;
            // Use the same ordinary/no-recall verified read handle used for
            // imports. On Windows both readers deny write and delete sharing.
            using var existing = OpenSource(candidate);
            if (!IsOrdinaryPath(candidate, directory: false) || existing.Length != length) return false;
            DateTime sourceWrite = File.GetLastWriteTimeUtc(source.SafeFileHandle);
            DateTime existingWrite = File.GetLastWriteTimeUtc(existing.SafeFileHandle);
            if (!MatchExactBytes(source, existing, length, visit.IsCurrent)) return false;
            return visit.TryPublish(() =>
            {
                if (source.Length != length || existing.Length != length
                    || sourceWrite != File.GetLastWriteTimeUtc(source.SafeFileHandle)
                    || existingWrite != File.GetLastWriteTimeUtc(existing.SafeFileHandle)
                    || !IsOrdinaryPath(candidate, directory: false))
                    throw new IOException("The existing document changed while checking the collection.");
                accept();
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // An unavailable or unstable collection file never earns reuse.
            // Fresh-copy publication still uses its non-overwriting name logic.
            return false;
        }
        finally { source.Position = 0; }
    }

    internal static bool MatchExactBytes(Stream first, Stream second, long admittedLength, Func<bool> current)
    {
        if (admittedLength is <= 0 or > MaximumBytes || !current()
            || first.Length != admittedLength || second.Length != admittedLength) return false;
        byte[] left = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        byte[]? right = null;
        try
        {
            right = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            long remaining = admittedLength;
            while (remaining > 0)
            {
                if (!current()) return false;
                int count = (int)Math.Min(remaining, CopyBufferSize);
                first.ReadExactly(left.AsSpan(0, count));
                if (!current()) return false;
                second.ReadExactly(right.AsSpan(0, count));
                if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return false;
                remaining -= count;
            }
            return current() && first.Length == admittedLength && second.Length == admittedLength;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(left, clearArray: true);
            if (right != null) ArrayPool<byte>.Shared.Return(right, clearArray: true);
        }
    }

    internal static bool CopyExactly(Stream source, Stream target, long admittedLength, Func<bool> current)
    {
        if (admittedLength is <= 0 or > MaximumBytes || !current() || source.Length != admittedLength) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            long remaining = admittedLength;
            while (remaining != 0)
            {
                if (!current()) return false;
                int read = source.Read(buffer, 0, (int)Math.Min(remaining, CopyBufferSize));
                if (read == 0 || !current()) return false;
                target.Write(buffer, 0, read);
                remaining -= read;
            }
            return current() && source.Length == admittedLength;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static void PublishCopy(string stage, string destination, string name, SafeFileHandle? handle)
    {
        if (!IsOrdinaryPath(destination, directory: true))
            throw new IOException("The document collection is no longer an ordinary local directory.");
        for (int suffix = 0; suffix < MaximumNameAttempts; suffix++)
        {
            string leaf = suffix == 0 ? name : Path.GetFileNameWithoutExtension(name) + " (" + suffix
                + ")" + Path.GetExtension(name);
            string target = Path.Combine(destination, leaf);
            try
            {
                if (handle is null)
                    File.Move(stage, target, overwrite: false);
                else if (!RenameWindowsStage(handle, target))
                    throw new IOException("Could not publish the staged document.");
                return;
            }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
        }
        throw new IOException("No unused document copy name was available.");
    }

    private static FileStream OpenSource(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan);

        const uint genericRead = 0x80000000, shareRead = 1, openExisting = 3;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, sequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFileW(path, genericRead, shareRead, IntPtr.Zero, openExisting,
            openReparsePoint | openNoRecall | sequentialScan, IntPtr.Zero);
        try
        {
            VerifyWindowsHandle(handle, path);
            var stream = new FileStream(handle, FileAccess.Read, CopyBufferSize, isAsync: false);
            handle = null!; // The stream owns the handle.
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    internal static FileStream OpenWindowsStage(string path, bool needRead = false)
    {
        const uint genericWrite = 0x40000000, delete = 0x00010000, readAttributes = 0x80, createNew = 1;
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, sequentialScan = 0x08000000;
        const uint genericRead = 0x80000000;
        SafeFileHandle handle = CreateFileW(path, genericWrite | delete | readAttributes | (needRead ? genericRead : 0), 0, IntPtr.Zero, createNew,
            openReparsePoint | openNoRecall | sequentialScan, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException("Could not create a new staging file.");
            var stream = new FileStream(handle, needRead ? FileAccess.ReadWrite : FileAccess.Write, CopyBufferSize, isAsync: false);
            handle = null!;
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    internal static bool RenameWindowsStage(SafeFileHandle handle, string target)
    {
        // FILE_RENAME_INFO: ReplaceIfExists=false and RootDirectory=NULL.
        byte[] name = Encoding.Unicode.GetBytes(target);
        int lengthOffset = IntPtr.Size * 2;
        int nameOffset = lengthOffset + sizeof(uint);
        byte[] record = new byte[nameOffset + name.Length + sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(lengthOffset), (uint)name.Length);
        name.CopyTo(record, nameOffset);
        return SetFileInformationByHandle(handle, 3 /* FileRenameInfo */, record, (uint)record.Length);
    }

    internal static void DiscardWindowsStage(SafeFileHandle handle) =>
        _ = SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, [1], 1);

    internal static void VerifyWindowsHandle(SafeFileHandle handle, string path)
    {
        if (handle.IsInvalid || GetFileType(handle) != 1 /* FILE_TYPE_DISK */
            || !GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, out FileAttributeTagInfo info, 8)
            || !IsOrdinary(info.Attributes, directory: false))
            throw new IOException("The selected file is not an ordinary local file.");

        var final = new StringBuilder(32_768);
        uint count = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
        if (count == 0 || count >= final.Capacity || count != final.Length || !MatchesWindowsFinalPath(path, final.ToString()))
            throw new IOException("The selected file did not resolve to its exact local path.");
    }

    internal static bool MatchesWindowsFinalPath(string expected, string actual)
    {
        const string prefix = @"\\?\";
        if (!actual.StartsWith(prefix, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> requested = expected.AsSpan(), observed = actual.AsSpan(prefix.Length);
        return IsOrdinaryDosFilePath(requested) && IsOrdinaryDosFilePath(observed)
            && char.ToUpperInvariant(requested[0]) == char.ToUpperInvariant(observed[0])
            && requested[1..].SequenceEqual(observed[1..]);
    }

    private static bool IsOrdinaryDosFilePath(ReadOnlySpan<char> path)
    {
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path[3..].IndexOfAny(':', '/', '\0') >= 0) return false;
        var parts = path[3..].Split('\\');
        foreach (var range in parts)
        {
            ReadOnlySpan<char> segment = path[3..][range];
            if (segment.IsEmpty || segment[^1] is ' ' or '.') return false;
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileAttributeTagInfo information, uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder finalName,
        uint characterCapacity, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, byte[] data, uint size);

    private static bool EnsureOrdinaryDirectory(string path, Func<bool> current)
    {
        if (!IsLocalAbsolutePath(path)) return false;
        var parts = PathAndAncestors(path);
        while (parts.TryPop(out string? directory))
        {
            if (!current()) return false;
            try
            {
                if (!IsOrdinary(File.GetAttributes(directory), directory: true)) return false;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!current()) return false;
                Directory.CreateDirectory(directory);
                if (!IsOrdinary(File.GetAttributes(directory), directory: true)) return false;
            }
        }
        return true;
    }

    private static bool IsOrdinaryPath(string path, bool directory)
    {
        if (!IsLocalAbsolutePath(path)) return false;
        var parts = PathAndAncestors(path);
        while (parts.TryPop(out string? candidate))
            if (!IsOrdinary(File.GetAttributes(candidate), directory || parts.Count != 0)) return false;
        return true;
    }

    private static bool IsOrdinary(FileAttributes attributes, bool directory) =>
        (attributes & Unavailable) == 0 && ((attributes & FileAttributes.Directory) != 0) == directory;

    private static bool IsLocalAbsolutePath(string path) =>
        Path.IsPathFullyQualified(path) && (!OperatingSystem.IsWindows()
            || (!path.StartsWith(@"\\", StringComparison.Ordinal)
                && Path.GetPathRoot(path) is { } root && new DriveInfo(root).DriveType != DriveType.Network));

    private static Stack<string> PathAndAncestors(string path)
    {
        var parts = new Stack<string>();
        for (string? parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            parent is not null; parent = Path.GetDirectoryName(parent))
            parts.Push(parent);
        return parts;
    }
}
