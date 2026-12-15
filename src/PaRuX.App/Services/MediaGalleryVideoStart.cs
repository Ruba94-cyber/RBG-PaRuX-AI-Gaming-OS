using System;
using System.IO;
using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Metadata admission for staging a Gallery image; format validation still uses the held bytes.</summary>
internal static class MediaGalleryVideoStart
{
    internal sealed class StagedImage(MediaGalleryItem item, string path, byte[] bytes)
    {
        private readonly byte[] _sha256 = SHA256.HashData(bytes);
        internal MediaGalleryItem Item { get; } = item;
        internal string Path { get; } = path;
        internal bool Matches(byte[] candidate) =>
            CryptographicOperations.FixedTimeEquals(_sha256, SHA256.HashData(candidate));
    }

    internal static bool CanOffer(MediaGalleryItem item) =>
        item.IsImage && !item.IsVideo && item.Status is { } status
        && (status.Equals("final", StringComparison.OrdinalIgnoreCase) || status.Equals("completed", StringComparison.OrdinalIgnoreCase))
        && MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out string path)
        && VideoStartImageUpload.IsSupportedGeneratedFileName(path);

    internal static string? ObserveLocalPath(MediaGalleryItem item, Func<string, bool>? localVolume = null,
        Func<string, FileAttributes>? attributes = null, Func<string, long>? length = null)
    {
        if (!CanOffer(item) || !MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out string path)) return null;
        localVolume ??= IsOrdinaryWindowsVolume;
        attributes ??= File.GetAttributes;
        length ??= value => new FileInfo(value).Length;
        try
        {
            if (!localVolume(path) || Path.GetDirectoryName(path) is not { } parent
                || CorporatePackagePathObservation.InspectDirectoryChain(parent, attributes) != DirectoryObservation.Ordinary
                || (attributes(path) & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0
                || !VideoStartImageUpload.IsAllowedSize(length(path))) return null;
            // An observation, not a filesystem lease. Preview reads are still bounded.
            return path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool IsOrdinaryWindowsVolume(string path) =>
        Path.GetPathRoot(path) is { Length: 3 } drive && char.IsAsciiLetter(drive[0]) && drive[1] == ':' && drive[2] == '\\'
        && new DriveInfo(drive).DriveType is DriveType.Fixed or DriveType.Removable;
}
