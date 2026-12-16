using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Publish only a new local copy of an already admitted Core ZIP.
/// Metadata observations are not a handle lease or an OS isolation guarantee.</summary>
internal static class CorporateBackupExportCopy
{
    internal sealed record Destination(string DirectoryPath, DriveType Drive, DateTime? CreatedUtc);

    internal static Destination? ObserveFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string original = Path.TrimEndingDirectorySeparator(path);
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!string.Equals(original, full, comparison) || Path.GetPathRoot(full) is not { } root) return null;
            // Do not probe a UNC, extended/device namespace or alternate stream.
            if (OperatingSystem.IsWindows() && (root.Length != 3 || !char.IsAsciiLetter(root[0])
                || root[1] != ':' || root[2] != '\\'
                || full[3..].Any(c => c is '/' or ':' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(c))
                || (full.Length > 3 && full[3..].Split('\\').Any(segment => segment.Length == 0 || segment[^1] is ' ' or '.'))))
                return null;
            var storage = new DriveInfo(root);
            DriveType drive = storage.DriveType;
            // The Windows picker requires a real local disk. Portable local
            // observers (including temporary Linux filesystems) can report Ram.
            bool localDrive = drive is DriveType.Fixed or DriveType.Removable
                || (!OperatingSystem.IsWindows() && drive == DriveType.Ram);
            if (!localDrive || CorporatePackagePathObservation.InspectDirectoryChain(full) != DirectoryObservation.Ordinary
                || (OperatingSystem.IsWindows() && storage.DriveFormat is not ("NTFS" or "ReFS")))
                return null;
            // On Unix a creation-time fallback can be the change time, which
            // this very write changes. Use this extra observation only on Windows.
            DateTime? createdUtc = OperatingSystem.IsWindows() ? Directory.GetCreationTimeUtc(full) : null;
            return createdUtc is { } time && time <= DateTime.UnixEpoch ? null : new(full, drive, createdUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string NewName(DateTime utc, Guid nonce) =>
        "parux-backup-" + utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" + nonce.ToString("N");

    internal static async Task<string?> PrepareAndSaveAsync(Destination destination,
        Func<CancellationToken, Task<byte[]>> readAdmittedArchive, DateTime utc, Guid nonce,
        Func<bool> ownsVisit, CancellationToken ct)
    {
        if (!ownsVisit() || ct.IsCancellationRequested || ObserveFolder(destination.DirectoryPath) != destination)
            return null;
        byte[] archive = await readAdmittedArchive(ct);
        return await SaveCopyAsync(destination, archive, utc, nonce, ownsVisit, ct);
    }

    private static FileStream CreatePrivateStage(string staging)
    {
        const FileOptions options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = identity.User ?? throw new UnauthorizedAccessException("No current-user SID.");
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(staging).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
                64 * 1024, options, acl);
        }
        return new FileStream(staging, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            BufferSize = 64 * 1024, Options = options, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    internal static Task<string?> SaveCopyAsync(Destination destination, ReadOnlyMemory<byte> admittedArchive,
        DateTime utc, Guid nonce, Func<bool> ownsVisit, CancellationToken ct)
    {
        if (admittedArchive.IsEmpty) throw new ArgumentException("A verified nonempty backup is required.");
        return SaveStreamedCopyAsync(destination, async (stage, token) =>
        {
            await stage.WriteAsync(admittedArchive, token);
            return admittedArchive.Length;
        }, utc, nonce, ownsVisit, ct);
    }

    internal static bool IsReviewedZipName(string? name)
    {
        if (name is not { Length: > 4 and <= 180 } || name.Trim() != name
            || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || name.Any(c => c is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*'
                || char.IsControl(c) || char.IsSurrogate(c)
                || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            return false;
        int extension = name.Length - 4;
        string stem = name[..extension];
        return stem.Trim() == stem && stem[^1] != '.' && stem[0] != '.'
            && !AgentRepositoryAliasValidation.IsWindowsReservedDeviceName(stem.Split('.')[0].TrimEnd(' '));
    }

    internal static async Task<string?> SaveStreamedCopyAsync(Destination destination,
        Func<Stream, CancellationToken, Task<long>> writeAdmittedArchive, DateTime utc, Guid nonce,
        Func<bool> ownsVisit, CancellationToken ct, string? reviewedFileName = null)
    {
        if (utc.Kind != DateTimeKind.Utc || nonce == Guid.Empty)
            throw new ArgumentException("A new UTC backup copy name is required.");
        if (!Current()) return null;

        string name = NewName(utc, nonce);
        string fileName = reviewedFileName ?? name + ".zip";
        if (!IsReviewedZipName(fileName)) return null;
        string final = Path.Combine(destination.DirectoryPath, fileName);
        if (File.Exists(final) || Directory.Exists(final))
            throw new IOException("A backup destination with that name already exists.");
        // The temporary leaf is independent of the owner-entered name.
        string staging = Path.Combine(destination.DirectoryPath, name + ".partial");
        bool created = false;
        DateTime? stagedUtc = null;
        long verifiedLength = 0;
        try
        {
            await using (var stream = CreatePrivateStage(staging))
            {
                created = true;
                if (!Current()) return null;
                stagedUtc = OperatingSystem.IsWindows() ? File.GetCreationTimeUtc(staging) : null;
                verifiedLength = await writeAdmittedArchive(stream, ct);
                if (!Current() || verifiedLength <= 0 || verifiedLength > BackupTransferLimits.MaximumCompressedImportBytes
                    || stream.Length != verifiedLength)
                    return null;
                await stream.FlushAsync(ct);
            }
            if (!Current()) return null;
            var partial = new FileInfo(staging);
            if ((partial.Attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0
                || partial.Length != verifiedLength
                || (stagedUtc is { } createdTime && partial.CreationTimeUtc != createdTime))
                return null;
            if (!ownsVisit() || ct.IsCancellationRequested) return null;
            // Never replace an existing ZIP, and never fall back to writing into it.
            File.Move(staging, final, overwrite: false);
            created = false;
            return fileName;
        }
        finally
        {
            // The folder may have gone away or changed. Do not clean up through
            // an unconfirmed name/parent; an unpublished .partial is not a ZIP.
            if (created && ObserveFolder(destination.DirectoryPath) == destination)
            {
                try
                {
                    var partial = new FileInfo(staging);
                    if ((stagedUtc is null || partial.CreationTimeUtc == stagedUtc)
                        && (partial.Attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) == 0)
                        File.Delete(staging);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        bool Current() => ownsVisit() && !ct.IsCancellationRequested && ObserveFolder(destination.DirectoryPath) == destination;
    }
}
