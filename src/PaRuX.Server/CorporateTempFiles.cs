using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>
/// Scratch space for extracted attachments and backup staging. The standard editions keep using the OS temp folder.
/// Corporate is portable and offline: decrypted or extracted document content must not be left in the host's
/// shared %TEMP%, so it goes to a <c>tmp</c> folder under the PaRuXData root, which is swept when the process
/// first uses it (a crash or kill can leave residue that no <c>finally</c> removed).
/// </summary>
internal static class CorporateTempFiles
{
    internal const string FolderName = "tmp";

    private static readonly Workspace SharedWorkspace = new();

    /// <summary>The scratch root: PaRuXData\tmp in Corporate, the OS temp folder otherwise.</summary>
    internal static string Root
    {
        get
        {
            if (!CorporateMode.IsActive) return Path.GetTempPath();
            return SharedWorkspace.PrepareCorporateRoot(PaRuXDataRoot.Path, LocalFileProtection.RestrictToCurrentUser);
        }
    }

    /// <summary>Pure rule, testable without the process environment.</summary>
    internal static string ResolveRoot(bool corporate, string dataRoot, string systemTemp) =>
        corporate ? Path.Combine(dataRoot, FolderName) : systemTemp;

    internal const string ProtectionFailureMessage =
        "Corporate could not protect its private scratch folder. Use a PaRuX folder owned by your account on a volume that supports per-user permissions.";

    internal const string WorkspaceBusyMessage =
        "Corporate scratch is in use or its ownership could not be verified. Close other PaRuX instances using this data folder and retry.";

    // Production keeps one workspace for the process lifetime. The lease file remains
    // empty on disk so other cooperating Core processes contend on the same file.
    // Tests use independent instances and can explicitly simulate process exit.
    internal sealed class Workspace : IDisposable
    {
        private const string LeaseName = ".parux-workspace-lease";
        private readonly object _gate = new();
        private string? _root;
        private FileStream? _lease;

        internal string PrepareCorporateRoot(string dataRoot, Func<string, bool> restrict)
        {
            string data = Path.GetFullPath(dataRoot);
            string root = ResolveRoot(true, data, string.Empty);
            lock (_gate)
            {
                try
                {
                    if (_root is not null && !string.Equals(_root, root, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw new UnauthorizedAccessException(ProtectionFailureMessage);
                    // Apply protection only to the fixed app-owned child.
                    if (Path.TrimEndingDirectorySeparator(data) == Path.GetPathRoot(data) ||
                        (OperatingSystem.IsWindows() && LocalFileProtection.IsSharedSystemFolder(data)))
                        throw new UnauthorizedAccessException(ProtectionFailureMessage);
                    var target = new DirectoryInfo(root);
                    for (DirectoryInfo? current = target; current != null; current = current.Parent)
                        if (current.LinkTarget != null)
                            throw new UnauthorizedAccessException(ProtectionFailureMessage);
                    Directory.CreateDirectory(root);
                    if (OperatingSystem.IsWindows())
                    {
                        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                        var acl = target.GetAccessControl(AccessControlSections.Owner);
                        if (identity.User is not { } owner || !owner.Equals(acl.GetOwner(typeof(SecurityIdentifier))))
                            throw new UnauthorizedAccessException(ProtectionFailureMessage);
                    }
                    // Check each checkout: ownership of a previous scan does not prove current privacy.
                    if (!restrict(root)) throw new UnauthorizedAccessException(ProtectionFailureMessage);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    throw new UnauthorizedAccessException(ProtectionFailureMessage);
                }

                if (_lease is null)
                {
                    _lease = Claim(root);
                    _root = root;
                    SweepResidue(root);
                }
                return root;
            }
        }

        private static FileStream Claim(string root)
        {
            string path = Path.Combine(root, LeaseName);
            try
            {
                if (new FileInfo(path).LinkTarget is not null) throw new IOException();
                try
                {
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        throw new IOException();
                }
                catch (FileNotFoundException) { }
                // Cooperating processes use the same local FileShare.None lease. Never truncate
                // another file here. Refuse a non-empty or incompatible leaf.
                var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    if (lease.Length != 0) throw new IOException();
                    return lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
            {
                throw new UnauthorizedAccessException(WorkspaceBusyMessage);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _lease?.Dispose();
                _lease = null;
                _root = null;
            }
        }
    }

    /// <summary>Best-effort cleanup of known PaRuX work directories after protection and lease admission.</summary>
    private static void SweepResidue(string root)
    {
        try
        {
            // Cap the inventory so unrelated directory contents cannot hold up startup.
            foreach (string directory in Directory.EnumerateDirectories(root).Take(256))
            {
                if (!IsManagedStage(Path.GetFileName(directory))) continue;
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                        Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsManagedStage(string name)
    {
        foreach (string prefix in new[] { "parux-att-", "parux-backup-", "parux-restore-" })
            if (name.StartsWith(prefix, StringComparison.Ordinal) &&
                name.Length == prefix.Length + 32 &&
                Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out var id) && id != Guid.Empty)
                return true;
        return false;
    }
}
