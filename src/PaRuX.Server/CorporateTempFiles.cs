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

    private static readonly object Gate = new();
    private static string? _swept;

    /// <summary>The scratch root: PaRuXData\tmp in Corporate, the OS temp folder otherwise.</summary>
    internal static string Root
    {
        get
        {
            if (!CorporateMode.IsActive) return Path.GetTempPath();
            return PrepareCorporateRoot(PaRuXDataRoot.Path, LocalFileProtection.RestrictToCurrentUser);
        }
    }

    /// <summary>Pure rule, testable without the process environment.</summary>
    internal static string ResolveRoot(bool corporate, string dataRoot, string systemTemp) =>
        corporate ? Path.Combine(dataRoot, FolderName) : systemTemp;

    internal const string ProtectionFailureMessage =
        "Corporate could not protect its private scratch folder. Use a PaRuX folder owned by your account on a volume that supports per-user permissions.";

    internal static string PrepareCorporateRoot(string dataRoot, Func<string, bool> restrict)
    {
        string data = Path.GetFullPath(dataRoot);
        string root = ResolveRoot(true, data, string.Empty);
        lock (Gate)
        {
            try
            {
                // Apply protection only to the fixed app-owned child, never to the containing path.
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
                // Check on every checkout: a successful earlier sweep is not current protection.
                if (!restrict(root)) throw new UnauthorizedAccessException(ProtectionFailureMessage);

                StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(_swept, root, comparison))
                {
                    SweepResidue(root);
                    _swept = root;
                }
                return root;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Do not expose a protected path or fall back to unprotected OS scratch.
                throw new UnauthorizedAccessException(ProtectionFailureMessage);
            }
        }
    }

    /// <summary>Best-effort cleanup after protection is established.</summary>
    private static void SweepResidue(string root)
    {
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(root))
                try { Directory.Delete(directory, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (string file in Directory.EnumerateFiles(root))
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Test seam: forget that the root was swept.</summary>
    internal static void ResetForTests() { lock (Gate) { _swept = null; } }
}
