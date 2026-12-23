using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PaRuX.Contracts;

/// <summary>Owner-selected, already-present files for one fixed local depth model. An import does
/// not change Hugging Face's cache or authorize network access.</summary>
public static class LocalDepthPackStorage
{
    private const int BufferSize = 128 * 1024;
    private const int MaximumPathCharacters = 1024;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, DeleteAccess = 0x00010000;
    private const uint ListDirectory = 1, ReadAttributes = 0x80, ShareRead = 1, ShareWrite = 2;
    private const uint CreateNew = 1, OpenExisting = 3, DirectoryFlags = 0x02000000;
    private const uint OpenNoRecall = 0x00100000, OpenReparsePoint = 0x00200000, SequentialScan = 0x08000000;
    private const uint BlockedAttributes = 0x00441440; // Recall, offline, reparse and device.
    private const uint DirectoryAttribute = 0x10;
    private const int FileBasicInfo = 0, FileRenameInfo = 3, FileDispositionInfo = 4;
    private const int FileAttributeTagInfo = 9, FileIdInfo = 18;

    public static Task ImportAsync(string selectedDirectory, CancellationToken ct) =>
        Task.Run(() =>
        {
            RequireWindows();
            ct.ThrowIfCancellationRequested();
            string target = GetManagedDirectory();
            if (!IsUnoccupiedFixedLocation(target))
                throw new DepthPackException("The managed depth destination is occupied or unavailable. No existing files were replaced.");
            Transfer(selectedDirectory, target, createParent: true, ct);
        }, ct);

    internal static bool CanImportAtManagedLocation()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return IsUnoccupiedFixedLocation(GetManagedDirectory()); }
        catch (Exception ex) when (IsReadFailure(ex)) { return false; }
    }

    private static bool IsUnoccupiedFixedLocation(string path) =>
        IsFixedLocation(path) && !IsSelectedPath(path);

    public static Task VerifyAsync(CancellationToken ct) =>
        Task.Run(() => Transfer(GetManagedDirectory(), null, createParent: false, ct), ct);

    public static Task<string> StageForRunAsync(string privateRunDirectory, CancellationToken ct) =>
        Task.Run(() =>
        {
            RequireWindows();
            string destination = Path.Combine(NormalizeDirectory(privateRunDirectory), "depth-model");
            Transfer(GetManagedDirectory(), destination, createParent: false, ct);
            return destination;
        }, ct);

    /// <summary>True when the explicit managed location is occupied or cannot safely be
    /// shown absent. Does not verify payloads or follow a reparse point.</summary>
    public static bool IsSelected()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return IsSelectedPath(GetManagedDirectory()); }
        catch (Exception ex) when (IsReadFailure(ex)) { return false; }
    }

    private static string GetManagedDirectory()
    {
        RequireWindows();
        try { return LocalDepthPack.DirectoryPath; }
        catch (Exception ex) when (IsReadFailure(ex)) { throw InvalidLocation(); }
    }

    internal static bool IsSelectedPath(string requested)
    {
        if (!IsFixedLocation(requested)) return false;
        string path = NormalizeDirectory(requested);
        try
        {
            string parentPath = Path.GetDirectoryName(path) ?? throw InvalidLocation();
            using var parent = FolderLease.Open(parentPath, createMissing: false, default);
            // The parents have passed exact-handle checks. Observe the leaf itself, regardless of type.
            using SafeFileHandle leaf = CreateFileW(path, ReadAttributes, 7 /* share read/write/delete */,
                IntPtr.Zero, OpenExisting, DirectoryFlags | OpenNoRecall | OpenReparsePoint, IntPtr.Zero);
            return !leaf.IsInvalid || !IsMissingError(Marshal.GetLastPInvokeError());
        }
        catch (DepthPackException ex) when (IsMissingError(ex.NativeError)) { return false; }
        catch (Exception ex) when (IsReadFailure(ex)) { return true; }
    }

    /// <summary>Observe only the length of the exact installed Corporate MiniLM leaf.
    /// No directory enumeration or content read; each path component is held locally
    /// and recall, reparse, replacement and other file types are refused.</summary>
    internal static string ObserveCorporateMiniLmFile(string approvedDataRoot, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        ct.ThrowIfCancellationRequested();
        try
        {
            string embeddingDirectory = System.IO.Path.Combine(approvedDataRoot, "ai-runtimes", "embeddings");
            string root = System.IO.Path.GetPathRoot(embeddingDirectory) ?? throw InvalidLocation();
            DriveType CurrentVolume() => new DriveInfo(root).DriveType;
            return ObserveCorporateMiniLmOnVolume(CurrentVolume, ObserveExactLeaf, ct);

            string ObserveExactLeaf(DriveType expectedVolume)
            {
                try
                {
                    using var directory = FolderLease.Open(embeddingDirectory, createMissing: false, ct,
                        expectedNamedMiniLmVolume: expectedVolume);
                    ct.ThrowIfCancellationRequested();
                    using var file = OpenExact(System.IO.Path.Combine(directory.Path, "model.onnx"),
                        GenericRead, ShareRead, OpenExisting, directory: false);
                    return ObserveHeldCorporateMiniLmFile(() => HasExactlyOneOrdinaryLink(file)
                            && CurrentVolume() == expectedVolume,
                        () => RandomAccess.GetLength(file), ct);
                }
                catch (DepthPackException ex) when (IsMissingError(ex.NativeError))
                {
                    ct.ThrowIfCancellationRequested();
                    return CorporateNamedEmbeddingAssetCheck.Missing;
                }
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        }
    }

    private static bool IsNamedMiniLmVolume(DriveType drive) => drive is DriveType.Fixed or DriveType.Removable;

    internal static string ObserveCorporateMiniLmOnVolume(Func<DriveType> currentVolume,
        Func<DriveType, string> observeExactLeaf, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DriveType expected = currentVolume();
        if (!IsNamedMiniLmVolume(expected)) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        ct.ThrowIfCancellationRequested();
        string result = observeExactLeaf(expected);
        ct.ThrowIfCancellationRequested();
        // Missing observations have no held leaf; don't publish missing if the
        // admitted volume is no longer observed after that exact failed open.
        return result != CorporateNamedEmbeddingAssetCheck.Missing || currentVolume() == expected
            ? result : CorporateNamedEmbeddingAssetCheck.Unconfirmed;
    }

    internal static string ObserveHeldCorporateMiniLmFile(Func<bool> currentOrdinaryLinkAndVolume,
        Func<long> length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!currentOrdinaryLinkAndVolume()) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        ct.ThrowIfCancellationRequested();
        long size = length();
        ct.ThrowIfCancellationRequested();
        return currentOrdinaryLinkAndVolume() ? CorporateNamedEmbeddingAssetCheck.ClassifyLength(size)
            : CorporateNamedEmbeddingAssetCheck.Unconfirmed;
    }

    /// <summary>Checks only the configured fallback marker and the one local model leaf it names.
    /// No role pins, legacy discovery, download, runtime load or package provenance assertion.</summary>
    internal static string ObserveCorporateOfflineChatStarter(string approvedDataRoot, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        ct.ThrowIfCancellationRequested();
        var heldFiles = new List<FileStream>(2);
        try
        {
            using var directory = FolderLease.Open(Path.Combine(approvedDataRoot, "models"),
                createMissing: false, ct, corporateReadOnlyVolume: true);
            return ObserveHeldCorporateOfflineChatStarter(OpenLeaf, ct);

            HeldCorporateStarterLeaf? OpenLeaf(string leaf)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(directory.Path, leaf);
                if (!IsOrdinaryDosPath(path)) throw InvalidLocation();
                SafeFileHandle? handle = null;
                try
                {
                    handle = OpenExact(path, GenericRead, ShareRead, OpenExisting, directory: false);
                    ct.ThrowIfCancellationRequested();
                    var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
                    heldFiles.Add(stream);
                    handle = null;
                    return new(stream, () => HasExactlyOneOrdinaryLink(stream.SafeFileHandle));
                }
                catch (DepthPackException ex) when (IsMissingError(ex.NativeError))
                {
                    ct.ThrowIfCancellationRequested();
                    return null;
                }
                finally { handle?.Dispose(); }
            }
        }
        catch (DepthPackException ex) when (IsMissingError(ex.NativeError))
        {
            ct.ThrowIfCancellationRequested();
            return CorporateNamedEmbeddingAssetCheck.Missing;
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        }
        finally { foreach (var file in heldFiles) file.Dispose(); }
    }

    private static bool HasExactlyOneOrdinaryLink(SafeFileHandle file) =>
        GetFileStandardInfo(file, 1 /* FileStandardInfo */, out var info, (uint)Marshal.SizeOf<FileStandardInfoData>())
        && info.NumberOfLinks == 1 && info.DeletePending == 0 && info.Directory == 0;

    // The marker remains held read-only (no shared write/delete) while the model
    // length and magic are checked through one separately held model handle.
    internal sealed record HeldCorporateStarterLeaf(Stream Stream, Func<bool> OrdinaryLink);

    internal static string ObserveHeldCorporateOfflineChatStarter(
        Func<string, HeldCorporateStarterLeaf?> open, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var marker = open(".corporate-default-model");
        if (marker is null) return CorporateNamedEmbeddingAssetCheck.Missing;
        if (!marker.OrdinaryLink()) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
        try
        {
            Span<byte> bytes = stackalloc byte[CorporateOfflineReadiness.MaximumStarterMarkerBytes + 1];
            int length = marker.Stream.ReadAtLeast(bytes, bytes.Length, false);
            ct.ThrowIfCancellationRequested();
            string? leaf = CorporateOfflineReadiness.DecodeStarterMarker(bytes[..length]);
            if (!CorporateOfflineReadiness.SafeGgufName(leaf) || leaf is null)
                return CorporateNamedEmbeddingAssetCheck.Incomplete;
            if (!marker.OrdinaryLink()) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
            var model = open(leaf);
            if (model is null) return marker.OrdinaryLink()
                ? CorporateNamedEmbeddingAssetCheck.Missing : CorporateNamedEmbeddingAssetCheck.Unconfirmed;
            ct.ThrowIfCancellationRequested();
            if (!model.OrdinaryLink()) return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
            if (model.Stream.Length < 65536) return CorporateNamedEmbeddingAssetCheck.Incomplete;
            Span<byte> magic = stackalloc byte[4];
            int read = model.Stream.ReadAtLeast(magic, magic.Length, false);
            ct.ThrowIfCancellationRequested();
            if (read != magic.Length || !marker.OrdinaryLink() || !model.OrdinaryLink())
                return CorporateNamedEmbeddingAssetCheck.Unconfirmed;
            return magic.SequenceEqual("GGUF"u8) ? CorporateNamedEmbeddingAssetCheck.Present : CorporateNamedEmbeddingAssetCheck.Incomplete;
        }
        catch (DecoderFallbackException)
        {
            ct.ThrowIfCancellationRequested();
            return CorporateNamedEmbeddingAssetCheck.Incomplete;
        }
    }

    /// <summary>Read only the existing fixed Corporate CPU members from held local handles.</summary>
    internal static CorporateCpuBundleObservation ObserveCorporateCpuFiles(string candidate)
    {
        if (!OperatingSystem.IsWindows()) return new(CorporateCpuBundleState.Unconfirmed);
        var held = new List<SafeFileHandle>(BundledCpuRuntimeSelection.CorporateWindowsCpuMembers.Count);
        try
        {
            using var directory = FolderLease.Open(candidate, createMissing: false, default, corporateReadOnlyVolume: true);
            foreach (string leaf in BundledCpuRuntimeSelection.CorporateWindowsCpuMembers)
            {
                var spelling = BundledCpuRuntimeSelection.InspectFixedMemberName(directory.Path, leaf);
                if (spelling == DirectoryObservation.Missing)
                    return new(leaf == "llama-server.exe" ? CorporateCpuBundleState.Missing : CorporateCpuBundleState.Incomplete);
                if (spelling != DirectoryObservation.Ordinary) return new(CorporateCpuBundleState.Unconfirmed);
                // OpenExact refuses redirected, recall-on-open and non-ordinary
                // handles before any file metadata is used. It never loads a DLL.
                held.Add(OpenExact(Path.Combine(directory.Path, leaf), GenericRead, ShareRead, OpenExisting, directory: false));
            }

            // Keep each fixed leaf and its ancestors open together while reading
            // identity, size and timestamps. No library is loaded or data read.
            Span<byte> stamp = stackalloc byte[56 * 5]; // one record per fixed file
            if (held.Count * 56 != stamp.Length) return new(CorporateCpuBundleState.Unconfirmed);
            long executableBytes = 0, executableWrite = 0;
            for (int i = 0; i < held.Count; i++)
            {
                var file = held[i];
                long bytes = RandomAccess.GetLength(file);
                if (bytes < (i == 0 ? BundledCpuRuntimeSelection.MinimumCorporateExecutableBytes : 1))
                    return new(CorporateCpuBundleState.Incomplete);
                Span<byte> record = stamp.Slice(i * 56, 56);
                if (!TryWriteInventoryRecord(file, bytes, record)
                    || BinaryPrimitives.ReadUInt64LittleEndian(record[8..]) == 0
                        && BinaryPrimitives.ReadUInt64LittleEndian(record[16..]) == 0)
                    return new(CorporateCpuBundleState.Unconfirmed);
                if (i == 0)
                {
                    executableBytes = bytes;
                    executableWrite = DateTime.FromFileTimeUtc(BinaryPrimitives.ReadInt64LittleEndian(record[32..])).Ticks;
                }
            }
            return new(CorporateCpuBundleState.Present, candidate, executableBytes, executableWrite)
            { FileSetWitness = Convert.ToHexString(stamp) };
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return new(CorporateCpuBundleState.Unconfirmed); }
        finally { foreach (SafeFileHandle file in held) file.Dispose(); }
    }

    /// <summary>Holds the existing ordinary Windows directory chain for an optional local read.
    /// No creation, recall, enumeration, writes, or link traversal are admitted.</summary>
    internal static HeldLocalReadDirectory? TryOpenExistingLocalReadDirectory(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsFixedLocation(path)) throw InvalidLocation();
        try
        {
            FolderLease held = FolderLease.Open(path, createMissing: false, ct);
            return new(held.Path, held);
        }
        catch (DepthPackException ex) when (IsMissingError(ex.NativeError))
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal sealed class HeldLocalReadDirectory(string directory, IDisposable lease) : IDisposable
    {
        private bool _disposed;

        internal FileStream? TryOpenLeaf(string leaf, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || leaf is "" or "." or ".." || !leaf.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                throw InvalidLocation();
            string path = System.IO.Path.Combine(directory, leaf);
            if (!IsOrdinaryDosPath(path)) throw InvalidLocation();
            SafeFileHandle? held = null;
            try
            {
                held = OpenExact(path, GenericRead, ShareRead, OpenExisting, directory: false);
                ct.ThrowIfCancellationRequested();
                var stream = new FileStream(held, FileAccess.Read, 8192, isAsync: false);
                held = null; // The stream owns the handle.
                return stream;
            }
            catch (DepthPackException ex) when (IsMissingError(ex.NativeError))
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }
            finally { held?.Dispose(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lease.Dispose();
        }
    }

    private static bool IsFixedLocation(string requested)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            string path = NormalizeDirectory(requested);
            string root = Path.GetPathRoot(path) ?? throw InvalidLocation();
            return new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return false; }
    }

    private static bool IsMissingError(int error) => error is 2 or 3;

    // Cheap inventory only. A matching stamp never substitutes for the content check on Verify or Generate.
    public static string? ReadInventoryStamp()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return ReadWindowsInventoryStamp(GetManagedDirectory(), LocalDepthPack.Assets, "parux-local-depth-v1\0"u8);
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    /// <summary>Exact local handle identity and change metadata only. Never reads model bytes.</summary>
    internal static string? ReadWindowsInventoryStamp(string directory, IReadOnlyList<LocalDepthAsset> assets,
        ReadOnlySpan<byte> stampDomain)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var source = FolderLease.Open(directory, createMissing: false, default);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(stampDomain);
            Span<byte> record = stackalloc byte[56];
            foreach (LocalDepthAsset asset in assets)
            {
                string path = Path.Combine(source.Path, asset.Name);
                using SafeFileHandle file = OpenExact(path, GenericRead, ShareRead, OpenExisting, directory: false);
                if (!TryWriteInventoryRecord(file, asset.Length, record)) return null;
                hash.AppendData(record);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static bool TryWriteInventoryRecord(SafeFileHandle file, long expectedBytes, Span<byte> record)
    {
        long length = RandomAccess.GetLength(file);
        if (length != expectedBytes ||
            !GetBasicInfo(file, FileBasicInfo, out BasicInfo basic, (uint)Marshal.SizeOf<BasicInfo>()))
            return false;
        Identity id = ReadIdentity(file);
        BinaryPrimitives.WriteUInt64LittleEndian(record, id.Volume);
        BinaryPrimitives.WriteUInt64LittleEndian(record[8..], id.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(record[16..], id.High);
        BinaryPrimitives.WriteInt64LittleEndian(record[24..], basic.CreationTime);
        BinaryPrimitives.WriteInt64LittleEndian(record[32..], basic.WriteTime);
        BinaryPrimitives.WriteInt64LittleEndian(record[40..], basic.ChangeTime);
        BinaryPrimitives.WriteInt64LittleEndian(record[48..], length);
        return true;
    }

    /// <summary>Issues a point-in-time receipt only from the same retained file whose bytes were read.</summary>
    internal static string? VerifyWindowsHeldAsset(string directory, LocalDepthAsset asset, byte[] stampDomain,
        string expectedStamp, CancellationToken ct)
    {
        RequireWindows();
        ct.ThrowIfCancellationRequested();
        if (asset.Name is "" or "." or ".." || asset.Name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw InvalidLocation();
        using var parent = FolderLease.Open(directory, createMissing: false, ct);
        using var stream = OpenSource(parent, asset);
        return VerifyHeldAsset(stream, asset, expectedStamp,
            () => ReadVerifiedHeldAssetStamp(stream.SafeFileHandle, asset.Length, stampDomain), ct);
    }

    internal sealed record VerifiedHeldAsset(string Stamp, IReviewedAssetLease Lease);

    // Explicit verification only. The caller already approved reading this exact
    // publisher-pinned asset once. No new lookup or digest is done after return.
    internal static VerifiedHeldAsset VerifyAndHoldWindowsAsset(string directory, LocalDepthAsset asset, byte[] domain,
        Action<Stream>? verifyStructure, CancellationToken ct)
    {
        RequireWindows();
        ct.ThrowIfCancellationRequested();
        if (asset.Name is "" or "." or ".." || asset.Name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw InvalidLocation();
        FolderLease? parent = null;
        FileStream? stream = null;
        try
        {
            parent = FolderLease.Open(directory, createMissing: false, ct);
            FileStream opened = stream = OpenSource(parent, asset);
            string? ReadStamp() => ReadVerifiedHeldAssetStamp(opened.SafeFileHandle, asset.Length, domain);
            string before = ReadStamp() ?? throw InvalidLocation();
            if (VerifyHeldAsset(stream, asset, before, ReadStamp, ct) is null)
                throw InvalidLocation();
            if (verifyStructure is not null)
            {
                stream.Position = 0;
                verifyStructure(stream);
            }
            ct.ThrowIfCancellationRequested();
            var lease = new ReviewedAssetLease(parent, stream, asset, domain, before);
            if (!lease.StillMatches()) throw InvalidLocation();
            var verified = new VerifiedHeldAsset(before, lease);
            stream = null;
            parent = null;
            return verified;
        }
        finally
        {
            try { stream?.Dispose(); }
            finally { parent?.Dispose(); }
        }
    }

    private static string? ReadVerifiedHeldAssetStamp(SafeFileHandle file, long length, byte[] stampDomain)
    {
        Span<byte> record = stackalloc byte[56];
        if (!TryWriteInventoryRecord(file, length, record)
            || BinaryPrimitives.ReadInt64LittleEndian(record[40..]) <= 0
            || (BinaryPrimitives.ReadUInt64LittleEndian(record[8..]) == 0
                && BinaryPrimitives.ReadUInt64LittleEndian(record[16..]) == 0)) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(stampDomain);
        hash.AppendData(record);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal interface IReviewedAssetLease : IDisposable
    {
        bool StillMatches();
    }

    private sealed class ReviewedAssetLease(FolderLease parent, FileStream input, LocalDepthAsset asset,
        byte[] domain, string expectedStamp) : IReviewedAssetLease
    {
        public bool StillMatches() =>
            ReadVerifiedHeldAssetStamp(input.SafeFileHandle, asset.Length, domain) == expectedStamp;

        public void Dispose()
        {
            try { input.Dispose(); }
            finally { parent.Dispose(); }
        }
    }

    // A previous exact verification is reusable only on the matching held file.
    // The local path and its ordinary held ancestors remain guarded on our
    // side. This does not attest a different process's open or cached weights.
    internal static IReviewedAssetLease? TryHoldReviewedWindowsAsset(string directory, LocalDepthAsset asset,
        byte[] stampDomain, string expectedStamp, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        ct.ThrowIfCancellationRequested();
        if (asset.Name is "" or "." or ".." || asset.Name.IndexOfAny(['/', '\\', ':']) >= 0
            || string.IsNullOrEmpty(expectedStamp))
            return null;
        FolderLease? parent = null;
        FileStream? input = null;
        try
        {
            parent = FolderLease.Open(directory, createMissing: false, ct);
            input = OpenSource(parent, asset);
            var held = new ReviewedAssetLease(parent, input, asset, stampDomain, expectedStamp);
            ct.ThrowIfCancellationRequested();
            if (!held.StillMatches()) return null;
            input = null;
            parent = null;
            return held;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
        finally
        {
            try { input?.Dispose(); }
            finally { parent?.Dispose(); }
        }
    }

    internal static string? VerifyHeldAsset(Stream input, LocalDepthAsset asset, string expectedStamp,
        Func<string?> readHeldStamp, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? before = readHeldStamp();
        if (before is null || !string.Equals(before, expectedStamp, StringComparison.Ordinal)
            || !VerifyAndCopy(input, null, asset, ct))
            return null;
        string? after = readHeldStamp();
        ct.ThrowIfCancellationRequested();
        return string.Equals(before, after, StringComparison.Ordinal) ? before : null;
    }

    private static void Transfer(string sourceDirectory, string? destination, bool createParent, CancellationToken ct)
    {
        RequireWindows();
        ct.ThrowIfCancellationRequested();
        try
        {
            TransferWindows(sourceDirectory, destination, createParent, LocalDepthPack.Assets, ct);
        }
        catch (Exception ex) when (IsReadFailure(ex) && ex is not DepthPackException)
        {
            // Neither the selected source nor the managed path belongs in user-facing diagnostics.
            throw new DepthPackException("The selected depth files could not be opened or verified safely.");
        }
    }

    internal static void TransferWindows(string sourceDirectory, string? destination, bool createParent,
        IReadOnlyList<LocalDepthAsset> assets, CancellationToken ct)
    {
        RequireWindows();
        ct.ThrowIfCancellationRequested();
        using var source = FolderLease.Open(sourceDirectory, createMissing: false, ct);
        if (destination is null)
        {
            foreach (LocalDepthAsset asset in assets)
            {
                ct.ThrowIfCancellationRequested();
                using var input = OpenSource(source, asset);
                if (!VerifyAndCopy(input, null, asset, ct)) throw InvalidAssets();
            }
            ct.ThrowIfCancellationRequested();
            return;
        }

        string target = NormalizeDirectory(destination);
        string parent = Path.GetDirectoryName(target) ?? throw InvalidLocation();
        using var targetParent = FolderLease.Open(parent, createParent, ct, receivesRename: true);
        ct.ThrowIfCancellationRequested();

        // Never reuse an occupied staging name. The exact staging directory handle stays open
        // through activation and never shares deletion or writes with an external opener.
        string staging = Path.Combine(targetParent.Path, ".depth-stage-" + Guid.NewGuid().ToString("N"));
        if (!CreateDirectoryW(staging, IntPtr.Zero))
            throw new DepthPackException("A private depth staging directory could not be created.");
        using SafeFileHandle stage = OpenExact(staging, ListDirectory | ReadAttributes | DeleteAccess,
            ShareRead, OpenExisting, directory: true);
        var created = new List<(string Path, Identity Identity)>(assets.Count);
        bool activated = false;
        try
        {
            foreach (LocalDepthAsset asset in assets)
            {
                ct.ThrowIfCancellationRequested();
                using var input = OpenSource(source, asset);
                string child = Path.Combine(staging, asset.Name);
                using SafeFileHandle outputHandle = OpenExact(child, GenericWrite | DeleteAccess, 0, CreateNew, directory: false);
                try { created.Add((child, ReadIdentity(outputHandle))); }
                catch
                {
                    TryMarkForDeletion(outputHandle);
                    throw;
                }
                using var output = new FileStream(outputHandle, FileAccess.Write, BufferSize, isAsync: false);
                if (!VerifyAndCopy(input, output, asset, ct)) throw InvalidAssets();
                ct.ThrowIfCancellationRequested();
                output.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            if (!RenameWithoutReplacement(stage, target))
                throw new DepthPackException("The managed depth destination is occupied or unavailable. No existing files were replaced.");
            activated = true;
        }
        finally
        {
            if (!activated)
            {
                // Refuse to delete a substituted file or walk an unexpected subtree.
                foreach (var item in created) TryRemoveExactFile(item.Path, item.Identity);
                TryMarkForDeletion(stage);
            }
        }
    }

    internal static bool CanInstallFixedCutoutLeaf(string destination)
        => string.Equals(destination, LocalCutoutModelPin.ManagedPath, StringComparison.Ordinal)
            && IsFixedLocation(destination) && !IsSelectedPath(destination);

    internal static void ImportFixedCutoutLeaf(string selected, string destination, CancellationToken ct)
    {
        // Use the existing no-recall Windows leases. This importer can target only the fixed Cutout leaf.
        RequireWindows();
        ct.ThrowIfCancellationRequested();
        if (!CanInstallFixedCutoutLeaf(destination) || !IsOrdinaryDosPath(selected)
            || !string.Equals(Path.GetFullPath(selected), selected, StringComparison.Ordinal)
            || !selected.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(selected) is not { } sourceParent
            || Path.GetDirectoryName(destination) is not { } targetParent
            || selected[3..].Split('\\').Any(IsReservedDatasetPathSegment)) throw InvalidLocation();

        using var source = FolderLease.Open(sourceParent, createMissing: false, ct);
        using var inputHandle = OpenExact(selected, GenericRead, ShareRead, OpenExisting, directory: false);
        using var input = new FileStream(inputHandle, FileAccess.Read, BufferSize, isAsync: false);
        if (!HasExactlyOneOrdinaryLink(inputHandle) || input.Length != LocalCutoutModelPin.Bytes)
            throw InvalidLocation();
        using var target = FolderLease.Open(targetParent, createMissing: true, ct, receivesRename: true);
        ct.ThrowIfCancellationRequested();
        string stagePath = Path.Combine(target.Path, ".cutout-stage-" + Guid.NewGuid().ToString("N"));
        // Exclusive, owned once; never remove a file by name on an uncertain path.
        using var stage = OpenExact(stagePath, GenericRead | GenericWrite | DeleteAccess, 0, CreateNew, directory: false,
            cleanFailedExclusiveCreate: true);
        FileStream? output = null;
        bool published = false;
        try
        {
            output = new FileStream(stage, FileAccess.ReadWrite, BufferSize, isAsync: false);
            published = VerifyAndPublishCutoutLeaf(input, output, LocalCutoutModelPin.Asset,
                () => HasExactlyOneOrdinaryLink(inputHandle) && HasExactlyOneOrdinaryLink(stage)
                    && RenameWithoutReplacement(stage, destination), ct);
            if (!published) throw InvalidLocation();
        }
        finally
        {
            if (!published) TryMarkForDeletion(stage);
            output?.Dispose();
        }
    }

    internal static bool VerifyAndPublishCutoutLeaf(Stream source, Stream stage, LocalDepthAsset asset,
        Func<bool> publish, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!asset.IsLfs || asset.Length is <= 0 or > LocalCutoutModelPin.Bytes
            || stage.Position != 0 || stage.Length != 0 || !VerifyAndCopy(source, stage, asset, ct))
            return false;
        if (stage is FileStream file) file.Flush(flushToDisk: true);
        else stage.Flush();
        stage.Position = 0;
        if (!VerifyAndCopy(stage, null, asset, ct)) return false;
        ct.ThrowIfCancellationRequested();
        return publish();
    }

    // Shared exact-read primitive for the preview-only dataset lane. Depth APIs and
    // their publication paths continue to use their own existing validation.
    internal static bool IsExactJsonLinesDatasetPath(string? path) =>
        path is not null && IsOrdinaryDosPath(path) && path.LastIndexOf('\\') > 2
        && (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
        && !path[3..].Split('\\').Any(IsReservedDatasetPathSegment);

    private static bool IsReservedDatasetPathSegment(string component)
    {
        int dot = component.IndexOf('.');
        string stem = (dot >= 0 ? component[..dot] : component).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    // The local connector may use a retained read only for these advertised
    // formats, under the exact selected folder. Never reopen the leaf by name in a parser.
    internal static bool IsExactOfficeTextDocumentPath(string root, string path)
    {
        if (!IsOrdinaryDosPath(root) || root.Length <= 3 || !IsOrdinaryDosPath(path)
            || path.Length <= root.Length + 1 || path[root.Length] != '\\'
            || !path.StartsWith(root, StringComparison.Ordinal)
            || !(path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".rtf", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase)))
            return false;
        return !path[3..].Split('\\').Any(IsReservedDatasetPathSegment);
    }

    internal static T? ReadExactOfficeTextDocument<T>(string selectedFolder, string path, int maximumBytes,
        CancellationToken ct, Func<Stream, DateTimeOffset, T?> read) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || maximumBytes <= 0) return null;
        string folder = selectedFolder.TrimEnd('\\');
        if (!IsExactOfficeTextDocumentPath(folder, path)
            || !string.Equals(Path.GetFullPath(folder), folder, StringComparison.Ordinal)
            || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)
            || Path.GetDirectoryName(path) is not { } parent) return null;

        using var directory = FolderLease.Open(parent, createMissing: false, ct);
        using var handle = OpenExact(path, GenericRead, ShareRead, OpenExisting, directory: false);
        using var stream = new FileStream(handle, FileAccess.Read, BufferSize, isAsync: false);
        return ReadHeldOfficeTextStream(stream, maximumBytes, ct, Observe, read);

        HeldOfficeFileState? Observe()
        {
            // The path can be exact even when the file is a hardlink to
            // another selection. Check the same held leaf, not its name.
            if (!HasExactlyOneOrdinaryLink(handle)
                || !GetBasicInfo(handle, FileBasicInfo, out BasicInfo state, (uint)Marshal.SizeOf<BasicInfo>())
                || (state.Attributes & BlockedAttributes) != 0)
                return null;
            return new(state.CreationTime, state.WriteTime, state.ChangeTime, state.Attributes);
        }
    }

    internal static bool IsOrdinaryOfficeEnumerationEntry(FileAttributes attributes, bool directory) =>
        ((uint)attributes & BlockedAttributes) == 0
            && ((attributes & FileAttributes.Directory) != 0) == directory;

    internal readonly record struct HeldOfficeFileState(long CreationTime, long WriteTime, long ChangeTime, uint Attributes);

    internal static T? ReadHeldOfficeTextStream<T>(Stream stream, int maximumBytes, CancellationToken ct,
        Func<HeldOfficeFileState?> observe, Func<Stream, DateTimeOffset, T?> read) where T : class
    {
        ct.ThrowIfCancellationRequested();
        long length = stream.Length;
        if (length <= 0 || length > maximumBytes || observe() is not { } before) return null;
        ct.ThrowIfCancellationRequested();
        T? result = read(stream, new DateTimeOffset(DateTime.FromFileTimeUtc(before.WriteTime)));
        ct.ThrowIfCancellationRequested();
        // Keep the entire ancestor chain and exact leaf held across both
        // single-link and no-recall metadata observations and parsing.
        return result is not null && stream.Length == length && observe() == before ? result : null;
    }

    internal static byte[] ReadExactJsonLinesDataset(string path, int maximumBytes, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Exact local dataset preview requires Windows.");
        ct.ThrowIfCancellationRequested();
        if (!IsExactJsonLinesDatasetPath(path) || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)
            || Path.GetDirectoryName(path) is not { } parent)
            throw new InvalidDataException("Choose an ordinary local JSONL or NDJSON file.");

        using var directory = FolderLease.Open(parent, createMissing: false, ct);
        using SafeFileHandle handle = OpenExact(path, GenericRead, ShareRead, OpenExisting, directory: false);
        using var stream = new FileStream(handle, FileAccess.Read, BufferSize, isAsync: false);
        long length = stream.Length;
        if (length is < 1 || length > maximumBytes
            || !GetBasicInfo(handle, FileBasicInfo, out BasicInfo before, (uint)Marshal.SizeOf<BasicInfo>()))
            throw new InvalidDataException("The complete local dataset is unavailable or exceeds the preview limit.");

        var snapshot = new byte[(int)length];
        for (int index = 0; index < snapshot.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(snapshot.AsSpan(index, Math.Min(BufferSize, snapshot.Length - index)));
            if (read == 0) throw new InvalidDataException("The local dataset changed while it was read.");
            index += read;
        }
        ct.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || stream.Length != length
            || !GetBasicInfo(handle, FileBasicInfo, out BasicInfo after, (uint)Marshal.SizeOf<BasicInfo>())
            || before.CreationTime != after.CreationTime || before.WriteTime != after.WriteTime
            || before.ChangeTime != after.ChangeTime || before.Attributes != after.Attributes)
            throw new InvalidDataException("The local dataset changed while it was read.");
        ct.ThrowIfCancellationRequested();
        return snapshot;
    }

    private static FileStream OpenSource(FolderLease source, LocalDepthAsset asset)
    {
        SafeFileHandle handle = OpenExact(Path.Combine(source.Path, asset.Name),
            GenericRead, ShareRead, OpenExisting, directory: false);
        try { return new FileStream(handle, FileAccess.Read, BufferSize, isAsync: false); }
        catch { handle.Dispose(); throw; }
    }

    internal static bool VerifyAndCopy(Stream input, Stream? output, LocalDepthAsset asset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input.Length != asset.Length || input.Position != 0) return false;
        using var hash = IncrementalHash.CreateHash(asset.IsLfs ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        if (!asset.IsLfs)
        {
            // Git metadata is verified against the pinned Git object identity, not a download authorization.
            hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {asset.Length}\0")));
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long remaining = asset.Length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, (int)Math.Min(BufferSize, remaining));
                if (count == 0) return false;
                hash.AppendData(buffer.AsSpan(0, count));
                output?.Write(buffer, 0, count);
                remaining -= count;
            }
            ct.ThrowIfCancellationRequested();
            return input.ReadByte() == -1 &&
                Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(asset.Digest, StringComparison.Ordinal);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private sealed class FolderLease : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];
        internal string Path { get; }

        private FolderLease(string path) => Path = path;

        internal static FolderLease Open(string requested, bool createMissing, CancellationToken ct,
            bool corporateReadOnlyVolume = false, DriveType? expectedNamedMiniLmVolume = null,
            bool receivesRename = false)
        {
            string path = NormalizeDirectory(requested);
            string root = System.IO.Path.GetPathRoot(path) ?? throw InvalidLocation();
            // Named MiniLM observes exactly the same fixed/removable local
            // volume kinds as the existing protected named-account store.
            // Other held readers keep their own volume policy.
            bool approved = expectedNamedMiniLmVolume is { } expected
                ? !createMissing && !corporateReadOnlyVolume && IsNamedMiniLmVolume(expected)
                    && new DriveInfo(root).DriveType == expected
                : corporateReadOnlyVolume
                ? !createMissing && CorporateModelImportPolicy.GetApprovedLocalPath(path) == path
                : new DriveInfo(root).DriveType == DriveType.Fixed;
            if (!approved) throw InvalidLocation();
            var lease = new FolderLease(path);
            try
            {
                string current = root;
                lease._handles.Add(OpenExact(current, ListDirectory | ReadAttributes, ShareRead, OpenExisting, directory: true));
                string[] segments = path[root.Length..].Split('\\');
                for (int index = 0; index < segments.Length; index++)
                {
                    string segment = segments[index];
                    // Windows opens the destination directory for writing to rename an entry into it,
                    // so only that last handle shares writes. Delete sharing stays denied, so the
                    // directory still cannot be renamed or replaced while it is held.
                    uint share = receivesRename && index == segments.Length - 1 ? ShareRead | ShareWrite : ShareRead;
                    ct.ThrowIfCancellationRequested();
                    current = System.IO.Path.Combine(current, segment);
                    // Each preceding component is open and protected against ordinary rename/replacement.
                    // Do not demand creation rights on existing system profile ancestors.
                    try
                    {
                        lease._handles.Add(OpenExact(current, ListDirectory | ReadAttributes, share, OpenExisting, directory: true));
                    }
                    catch (DepthPackException ex) when (createMissing && IsMissingError(ex.NativeError))
                    {
                        if (!CreateDirectoryW(current, IntPtr.Zero)
                            && Marshal.GetLastPInvokeError() != 183 /* ERROR_ALREADY_EXISTS */)
                            throw InvalidLocation();
                        lease._handles.Add(OpenExact(current, ListDirectory | ReadAttributes, share, OpenExisting, directory: true));
                    }
                }
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }

        public void Dispose()
        {
            for (int i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
        }
    }

    private static string NormalizeDirectory(string value)
    {
        string trimmed = value.TrimEnd('\\');
        if (!IsOrdinaryDosPath(trimmed) || trimmed.Length == 3) throw InvalidLocation();
        string full;
        try { full = Path.GetFullPath(trimmed); }
        catch (Exception ex) when (IsReadFailure(ex)) { throw InvalidLocation(); }
        if (!string.Equals(full, trimmed, StringComparison.Ordinal)) throw InvalidLocation();
        return full;
    }

    private static bool IsOrdinaryDosPath(string path)
    {
        if (path.Length is < 3 or > MaximumPathCharacters || !char.IsAsciiLetter(path[0])
            || path[1] != ':' || path[2] != '\\' || path.AsSpan(3).IndexOfAny(':', '/', '\0') >= 0)
            return false;
        if (path.Length == 3) return true;
        foreach (string segment in path[3..].Split('\\'))
            if (segment.Length == 0 || segment[^1] is ' ' or '.'
                || segment.Any(ch => char.IsControl(ch) || ch is '<' or '>' or '"' or '|' or '?' or '*'))
                return false;
        return true;
    }

    private static SafeFileHandle OpenExact(string path, uint access, uint share, uint disposition, bool directory,
        bool cleanFailedExclusiveCreate = false)
    {
        uint flags = OpenNoRecall | OpenReparsePoint | (directory ? DirectoryFlags : SequentialScan);
        var handle = CreateFileW(path, access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw InvalidLocation(Marshal.GetLastPInvokeError());
            if (GetFileType(handle) != 1 || !GetAttributeTag(handle, FileAttributeTagInfo, out AttributeTagInfo tag, 8)
                || (tag.Attributes & BlockedAttributes) != 0
                || ((tag.Attributes & DirectoryAttribute) != 0) != directory)
                throw InvalidLocation();

            var finalName = new StringBuilder(MaximumPathCharacters + 5);
            uint count = GetFinalPathNameByHandleW(handle, finalName, (uint)finalName.Capacity, 0);
            if (count == 0 || count >= finalName.Capacity || count != finalName.Length
                || !MatchesWindowsFinalPath(path, finalName.ToString()))
                throw InvalidLocation();
            return handle;
        }
        catch
        {
            if (cleanFailedExclusiveCreate && disposition == CreateNew && !handle.IsInvalid)
                TryMarkForDeletion(handle); // CREATE_NEW returned this new file's own handle.
            handle.Dispose();
            throw;
        }
    }

    internal static bool MatchesWindowsFinalPath(string expected, string actual)
    {
        const string prefix = @"\\?\";
        if (!IsOrdinaryDosPath(expected) || !actual.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string reported = actual[prefix.Length..];
        return IsOrdinaryDosPath(reported)
            && char.ToUpperInvariant(reported[0]) == char.ToUpperInvariant(expected[0])
            && reported.AsSpan(1).SequenceEqual(expected.AsSpan(1));
    }

    private static bool RenameWithoutReplacement(SafeFileHandle stage, string target)
    {
        // FILE_RENAME_INFO: the zeroed union is ReplaceIfExists=false, and RootDirectory=NULL.
        // On x64 the pointer alignment moves RootDirectory to offset 8, not offset 4.
        byte[] name = Encoding.Unicode.GetBytes(target);
        int lengthOffset = IntPtr.Size * 2;
        int nameOffset = lengthOffset + sizeof(uint);
        byte[] buffer = new byte[nameOffset + name.Length + sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(lengthOffset), (uint)name.Length);
        name.CopyTo(buffer, nameOffset);
        return SetFileInformationByHandle(stage, FileRenameInfo, buffer, (uint)buffer.Length);
    }

    private static void TryRemoveExactFile(string path, Identity expected)
    {
        try
        {
            using var file = OpenExact(path, GenericRead | DeleteAccess, ShareRead, OpenExisting, directory: false);
            if (ReadIdentity(file).Equals(expected)) TryMarkForDeletion(file);
        }
        catch (Exception ex) when (IsReadFailure(ex)) { }
    }

    private static void TryMarkForDeletion(SafeFileHandle handle) =>
        _ = SetFileInformationByHandle(handle, FileDispositionInfo, [1], 1);

    private static Identity ReadIdentity(SafeFileHandle handle)
    {
        if (!GetIdentity(handle, FileIdInfo, out Identity result, 24)) throw InvalidLocation();
        return result;
    }

    private static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local depth import requires Windows.");
    }

    private static DepthPackException InvalidAssets() =>
        new("The selected folder does not contain all exact files for the supported depth model.");

    private static DepthPackException InvalidLocation(int nativeError = 0) =>
        new("The depth files must be ordinary files in a fixed local Windows folder.", nativeError);

    private sealed class DepthPackException(string message, int nativeError = 0) : IOException(message)
    {
        internal int NativeError { get; } = nativeError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identity { public ulong Volume, Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public long CreationTime, AccessTime, WriteTime, ChangeTime; public uint Attributes; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
        uint capacity, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfoData
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileStandardInfo(SafeFileHandle file, int informationClass,
        out FileStandardInfoData info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributeTag(SafeFileHandle handle, int informationClass, out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdentity(SafeFileHandle handle, int informationClass, out Identity info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInfo(SafeFileHandle handle, int informationClass, out BasicInfo info, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        byte[] info, uint size);
}
