using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Read-only Windows Corporate admission for the private legacy RAG database and SQLite journals.
/// This is a path-based precondition, not an atomic attestation of SQLite's later handles.</summary>
internal static class CorporateRagStorageAdmission
{
    private const string Failure =
        "Corporate cannot verify that its local RAG database is private. Use an owned Windows package directory with per-user permissions.";
    private static readonly string[] Suffixes = ["", "-wal", "-shm", "-journal"];

    [SupportedOSPlatform("windows")]
    internal static void RequireProtected(string databasePath)
    {
        try
        {
            string server = PreflightLocalStorage(PaRuXDataRoot.Path, databasePath, Path.GetFullPath,
                driveRoot => new DriveInfo(driveRoot).DriveType is DriveType.Fixed or DriveType.Removable,
                path => (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory);
            string expected = Path.Combine(server, "rag.db");
            var directory = new DirectoryInfo(server);

            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = identity.User ?? throw Refused();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var acl = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (!HasPrivateRules(acl, owner, system, directory: true))
                throw Refused();

            foreach (string suffix in Suffixes)
            {
                var leaf = new FileInfo(expected + suffix);
                if (leaf.LinkTarget != null)
                    throw Refused();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(leaf.FullName); }
                catch (FileNotFoundException) { continue; } // New leaves inherit the verified server DACL.
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !HasPrivateRules(leaf.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
                        owner, system, directory: false))
                    throw Refused();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
        {
            // Do not disclose absolute protected paths and never rewrite unverified existing ACLs.
            throw Refused();
        }
    }

    // The platform-free ordering seam also proves a refused parent never triggers a child probe.
    internal static string PreflightLocalStorage(string dataRoot, string databasePath,
        Func<string, string> canonicalize, Func<string, bool> localDrive, Func<string, bool> ordinaryDirectory)
    {
        // Refuse UNC (including device/extended namespaces), drive-relative paths and ADS
        // before calling even the canonicalizer. Only a native DOS drive path is in scope.
        if (!IsNativeDrivePath(dataRoot) || !IsNativeDrivePath(databasePath)) throw Refused();

        string data = canonicalize(dataRoot).Replace('/', '\\').TrimEnd('\\');
        string database = canonicalize(databasePath).Replace('/', '\\');
        if (!IsNativeDrivePath(data) || !IsNativeDrivePath(database)) throw Refused();
        string server = data + "\\server";
        if (!string.Equals(database, server + "\\rag.db", StringComparison.OrdinalIgnoreCase)) throw Refused();

        string root = server[..3];
        if (!localDrive(root)) throw Refused();

        string current = root;
        if (!ordinaryDirectory(current)) throw Refused();
        foreach (string segment in server[3..].Split('\\'))
        {
            current = current.EndsWith('\\') ? current + segment : current + "\\" + segment;
            if (!ordinaryDirectory(current)) throw Refused();
        }
        return server;
    }

    private static bool IsNativeDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' &&
        !path.AsSpan(2).Contains(':');

    private static UnauthorizedAccessException Refused() => new(Failure);

    [SupportedOSPlatform("windows")]
    private static bool HasPrivateRules(FileSystemSecurity acl, SecurityIdentifier owner, SecurityIdentifier system, bool directory)
    {
        // Inspect descriptor ACE types, not just the projected FileSystemAccessRules list.
        // A missing/null DACL or an unrecognized conditional/object ACE cannot prove privacy.
        var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.Owner is not { } actualOwner || !owner.Equals(actualOwner) ||
            descriptor.DiscretionaryAcl is not { } dacl ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
            (directory && (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0))
            return false;

        bool ownerFull = false, systemFull = false;
        foreach (GenericAce entry in dacl)
        {
            if (entry is not CommonAce { AceType: AceType.AccessAllowed } rule) return false;
            bool isOwner = owner.Equals(rule.SecurityIdentifier);
            bool isSystem = system.Equals(rule.SecurityIdentifier);
            if (!isOwner && !isSystem) return false;

            bool usable = (rule.AccessMask & (int)FileSystemRights.FullControl) == (int)FileSystemRights.FullControl &&
                          (rule.AceFlags & (AceFlags.InheritOnly | AceFlags.NoPropagateInherit)) == 0 &&
                          (!directory || (rule.AceFlags & AceFlags.ObjectInherit) != 0);
            if (usable)
            {
                ownerFull |= isOwner;
                systemFull |= isSystem;
            }
        }
        return ownerFull && systemFull;
    }
}
